use ash::vk::{self, Handle};
use pixelforge::decoder::{DecodeConfig, DecodedFrame, Decoder, FramePoll};
use pixelforge::VideoContext;
use pixelforge::{BitDepth, ChromaFormat, Codec, DownloadedFrame, VideoContextBuilder, YuvDownloader};
use std::{collections::VecDeque, panic::{AssertUnwindSafe, catch_unwind}, ptr, slice};

struct Session {
    picture: Option<DecodedFrame>,
    context: VideoContext,
    decoder: Decoder,
    downloader: YuvDownloader,
    frame: Option<DownloadedFrame>,
    color: [u8; 4],
    changes: VecDeque<(i64, [u8; 4])>,
}

#[repr(C)]
pub struct Frame {
    y: *const u8,
    uv: *const u8,
    width: u32,
    height: u32,
    bit_depth: u32,
    full_range: u32,
    primaries: u32,
    transfer: u32,
    matrix: u32,
    timestamp: i64,
}

type BridgeResult<T> = Result<T, Box<dyn std::error::Error>>;

fn run<T>(message: *mut u8, capacity: usize, failure: T, action: impl FnOnce() -> BridgeResult<T>) -> T {
    let error = match catch_unwind(AssertUnwindSafe(action)) {
        Ok(Ok(value)) => return value,
        Ok(Err(error)) => error.to_string(),
        Err(_) => String::from("Vulkan AV1 decoder failed unexpectedly."),
    };
    if !message.is_null() && capacity != 0 {
        let length = error.len().min(capacity - 1);
        unsafe {
            ptr::copy_nonoverlapping(error.as_ptr(), message, length);
            *message.add(length) = 0;
        }
    }
    failure
}

#[unsafe(no_mangle)]
pub extern "C" fn hk_vulkan_av1_create(message: *mut u8, capacity: usize) -> *mut std::ffi::c_void {
    hk_vulkan_av1_create_on_adapter(0, message, capacity)
}

#[unsafe(no_mangle)]
pub extern "C" fn hk_vulkan_av1_create_on_adapter(adapter: u64, message: *mut u8, capacity: usize) -> *mut std::ffi::c_void {
    run(message, capacity, ptr::null_mut(), || {
        let mut builder = VideoContextBuilder::new().require_decode(Codec::AV1);
        builder.haishin_adapter = adapter;
        let context = builder.build()?;
        let decoder = Decoder::new(context.clone(), DecodeConfig::new(Codec::AV1)
            .with_consumer_queue_family(context.compute_queue_family()))?;
        let downloader = YuvDownloader::new(&context)?;
        let session = Session { picture: None, context, decoder, downloader, frame: None, color: [0, 2, 2, 2], changes: VecDeque::new() };
        Ok(Box::into_raw(Box::new(session)).cast())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn hk_vulkan_av1_push(handle: *mut std::ffi::c_void, data: *const u8,
    length: usize, timestamp: i64, message: *mut u8, capacity: usize) -> i32 {
    run(message, capacity, -1, || {
        let session = unsafe { &mut *handle.cast::<Session>() };
        let data = unsafe { slice::from_raw_parts(data, length) };
        if let Some(color) = pixelforge::haishin_av1_color(data)? {
            let previous = session.changes.back().map_or(session.color, |entry| entry.1);
            if color != previous {
                if session.changes.len() == 64 {
                    return Err("Too many pending AV1 sequence color changes.".into());
                }
                session.changes.push_back((timestamp, color));
            }
        }
        session.decoder.decode(data, timestamp as u64)?;
        Ok(1)
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn hk_vulkan_av1_next(handle: *mut std::ffi::c_void, frame: *mut Frame,
    message: *mut u8, capacity: usize) -> i32 {
    let result = unsafe { hk_vulkan_av1_next_image(handle, frame, ptr::null_mut(), message, capacity) };
    if result != 1 { return result; }
    unsafe { hk_vulkan_av1_download(handle, frame, message, capacity) }
}

#[repr(C)]
pub struct Image {
    image: u64,
    layout: i32,
    layer: u32,
}

// The decoder may reuse its DPB at the next decode. The caller completes a
// fenced copy before returning to the decoder and never retains this image.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn hk_vulkan_av1_next_image(handle: *mut std::ffi::c_void, frame: *mut Frame,
    image: *mut Image, message: *mut u8, capacity: usize) -> i32 {
    run(message, capacity, -1, || {
        let session = unsafe { &mut *handle.cast::<Session>() };
        session.picture = None;
        let decoded = match session.decoder.try_next_frame()? {
            FramePoll::Frame(frame) => frame,
            FramePoll::Pending => return Ok(0),
            FramePoll::Finished => return Ok(2),
        };
        if decoded.chroma_format() != ChromaFormat::Yuv420 {
            return Err("Vulkan AV1 input requires 4:2:0 video.".into());
        }
        let timestamp = decoded.pts() as i64;
        while session.changes.front().is_some_and(|entry| entry.0 <= timestamp) {
            session.color = session.changes.pop_front().unwrap().1;
        }
        let [full_range, primaries, transfer, matrix] = session.color.map(u32::from);
        unsafe {
            *frame = Frame {
                y: ptr::null(), uv: ptr::null(), width: decoded.width(), height: decoded.height(),
                bit_depth: if decoded.bit_depth() == BitDepth::Ten { 10 } else { 8 },
                full_range, primaries, transfer, matrix, timestamp,
            };
            if !image.is_null() {
                *image = Image { image: decoded.image().as_raw(), layout: decoded.layout().as_raw(),
                    layer: decoded.array_layer() };
            }
        }
        session.picture = Some(decoded);
        Ok(1)
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn hk_vulkan_av1_download(handle: *mut std::ffi::c_void, frame: *mut Frame,
    message: *mut u8, capacity: usize) -> i32 {
    run(message, capacity, -1, || {
        let session = unsafe { &mut *handle.cast::<Session>() };
        let picture = session.picture.take().ok_or("Missing AV1 picture.")?;
        let downloaded = session.frame.insert(session.downloader.download(&picture)?);
        unsafe {
            (*frame).y = downloaded.y.as_ptr();
            (*frame).uv = downloaded.uv.as_ptr();
        }
        Ok(1)
    })
}

// Keep the Vulkan device alive independently of the decoder. Queue access must
// use pixelforge's lock, even when compute and decode share a queue family.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn hk_vulkan_av1_retain_context(handle: *mut std::ffi::c_void,
    physical: *mut usize, device: *mut usize, family: *mut u32) -> *mut VideoContext {
    let context = unsafe { &(*handle.cast::<Session>()).context };
    unsafe {
        *physical = context.physical_device().as_raw() as usize;
        *device = context.device().handle().as_raw() as usize;
        *family = context.compute_queue_family();
    }
    Box::into_raw(Box::new(context.clone()))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn hk_vulkan_av1_submit(context: *const VideoContext,
    command: usize, fence: u64) -> i32 {
    run(ptr::null_mut(), 0, -1, || {
        let context = unsafe { &*context };
        let queue = context.compute_queue();
        let command = vk::CommandBuffer::from_raw(command as u64);
        let submit = vk::SubmitInfo::default().command_buffers(slice::from_ref(&command));
        let fence = vk::Fence::from_raw(fence);
        unsafe {
            context.submit(queue, &[submit], fence)?;
            if let Err(err) = context.device().wait_for_fences(&[fence], true, 5_000_000_000) {
                // Never free command resources while the queue can still use them.
                context.wait_queue_idle(queue)?;
                return Err(err.into());
            }
        }
        Ok(1)
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn hk_vulkan_av1_release_context(context: *mut VideoContext) {
    let _ = catch_unwind(AssertUnwindSafe(|| unsafe { drop(Box::from_raw(context)); }));
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn hk_vulkan_av1_finish(handle: *mut std::ffi::c_void, message: *mut u8, capacity: usize) -> i32 {
    run(message, capacity, -1, || {
        let session = unsafe { &mut *handle.cast::<Session>() };
        session.decoder.finish()?;
        Ok(1)
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn hk_vulkan_av1_destroy(handle: *mut std::ffi::c_void) {
    if !handle.is_null() {
        let _ = catch_unwind(AssertUnwindSafe(|| unsafe { drop(Box::from_raw(handle.cast::<Session>())); }));
    }
}
