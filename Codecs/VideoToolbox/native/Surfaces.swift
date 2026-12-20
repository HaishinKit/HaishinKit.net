import CoreVideo
import Foundation
import IOSurface
import IOKit
import Metal

private let nv12 = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
private let p010 = kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange

func packedSize(_ image: CVPixelBuffer) -> Int {
    CVPixelBufferGetWidth(image) * CVPixelBufferGetHeight(image) * 3 /
        (CVPixelBufferGetPixelFormatType(image) == p010 ? 1 : 2)
}

private func valid(_ width: Int, _ height: Int) -> Bool {
    (2...8192).contains(width) && (2...8192).contains(height) && (width | height) & 1 == 0
}

func matchesSurface(_ image: CVPixelBuffer, width: Int, height: Int, hlg: Bool) -> Bool {
    CVPixelBufferGetWidth(image) == width && CVPixelBufferGetHeight(image) == height &&
        CVPixelBufferGetPixelFormatType(image) == (hlg ? p010 : nv12) &&
        CVPixelBufferGetPlaneCount(image) == 2 &&
        (0..<2).allSatisfy { plane in
            CVPixelBufferGetWidthOfPlane(image, plane) == width >> plane &&
            CVPixelBufferGetHeightOfPlane(image, plane) == height >> plane &&
            CVPixelBufferGetBytesPerRowOfPlane(image, plane) >= width * (hlg ? 2 : 1)
        }
}

func transferPixels(_ image: CVPixelBuffer, _ pixels: UnsafeMutableRawPointer, _ size: Int, read: Bool) -> Bool {
    let flags: CVPixelBufferLockFlags = read ? .readOnly : []
    guard size >= packedSize(image), CVPixelBufferLockBaseAddress(image, flags) == kCVReturnSuccess else { return false }
    defer { CVPixelBufferUnlockBaseAddress(image, flags) }
    let height = CVPixelBufferGetHeight(image)
    let rowBytes = CVPixelBufferGetWidth(image) * (CVPixelBufferGetPixelFormatType(image) == p010 ? 2 : 1)
    for plane in 0..<2 {
        let stride = CVPixelBufferGetBytesPerRowOfPlane(image, plane)
        guard stride >= rowBytes, CVPixelBufferGetHeightOfPlane(image, plane) >= height >> plane,
              let base = CVPixelBufferGetBaseAddressOfPlane(image, plane) else { return false }
        for row in 0..<(height >> plane) {
            let raw = pixels.advanced(by: (plane * height + row) * rowBytes)
            let mapped = base.advanced(by: row * stride)
            if read { raw.copyMemory(from: mapped, byteCount: rowBytes) }
            else { mapped.copyMemory(from: raw, byteCount: rowBytes) }
        }
    }
    return true
}

// Reuse buffers only when all CVPixelBuffer references and external surface users have released them.
private final class SurfacePool: @unchecked Sendable {
    static let shared = SurfacePool()
    private let lock = NSLock()
    private var last: (Int, Int, Bool)?
    private var pool: CVPixelBufferPool?

    func make(_ w: Int, _ h: Int, _ hlg: Bool) throws -> CVPixelBuffer {
        guard valid(w, h) else { throw EncoderError.invalidAccessUnit }
        return try lock.withLock {
            if last?.0 != w || last?.1 != h || last?.2 != hlg {
                let attributes: [CFString: Any] = [
                    kCVPixelBufferWidthKey: w, kCVPixelBufferHeightKey: h,
                    kCVPixelBufferPixelFormatTypeKey: hlg ? p010 : nv12,
                    kCVPixelBufferMetalCompatibilityKey: true, kCVPixelBufferIOSurfacePropertiesKey: [:] as [String: Any]
                ]
                var replacement: CVPixelBufferPool?
                try check(CVPixelBufferPoolCreate(nil, nil, attributes as CFDictionary, &replacement))
                pool = replacement
                last = (w, h, hlg)
            }
            guard let pool else { throw EncoderError.invalidAccessUnit }
            var image: CVPixelBuffer?
            try check(CVPixelBufferPoolCreatePixelBuffer(nil, pool, &image))
            guard let image else { throw EncoderError.invalidAccessUnit }
            if hlg {
                CVBufferSetAttachment(image, kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_2020, .shouldPropagate)
                CVBufferSetAttachment(image, kCVImageBufferTransferFunctionKey, kCVImageBufferTransferFunction_ITU_R_2100_HLG, .shouldPropagate)
                CVBufferSetAttachment(image, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_2020, .shouldPropagate)
            }
            return image
        }
    }
}

@_cdecl("hk_vt_surface_upload")
public func uploadSurface(_ width: Int32, _ height: Int32, _ hlg: Int32, _ source: UnsafeMutableRawPointer, _ size: Int32) -> UnsafeMutableRawPointer? {
    guard let image = try? SurfacePool.shared.make(Int(width), Int(height), hlg != 0),
          transferPixels(image, source, Int(size), read: false) else { return nil }
    return Unmanaged.passRetained(image).toOpaque()
}

@_cdecl("hk_vt_surface_read")
public func readSurface(_ image: UnsafeMutableRawPointer, _ destination: UnsafeMutableRawPointer, _ size: Int32) -> Int32 {
    let buffer = Unmanaged<CVPixelBuffer>.fromOpaque(image).takeUnretainedValue()
    return transferPixels(buffer, destination, Int(size), read: true) ? 1 : 0
}

@_cdecl("hk_vt_surface_retain")
public func retainSurface(_ image: UnsafeMutableRawPointer) -> UnsafeMutableRawPointer {
    Unmanaged<CVPixelBuffer>.fromOpaque(image).retain().toOpaque()
}

@_cdecl("hk_vt_surface_release")
public func releaseSurface(_ image: UnsafeMutableRawPointer) {
    Unmanaged<CVPixelBuffer>.fromOpaque(image).release()
}

@_cdecl("hk_vt_surface_export")
public func exportSurface(_ image: UnsafeMutableRawPointer) -> UInt32 {
    let buffer = Unmanaged<CVPixelBuffer>.fromOpaque(image).takeUnretainedValue()
    guard let surface = CVPixelBufferGetIOSurface(buffer)?.takeUnretainedValue() else { return 0 }
    return IOSurfaceCreateMachPort(surface)
}

@_cdecl("hk_vt_surface_close_port")
public func closePort(_ port: UInt32) {
    mach_port_deallocate(mach_task_self_, port)
}

@_cdecl("hk_vt_surface_import")
public func importSurface(_ port: UInt32, _ width: Int32, _ height: Int32, _ hlg: Int32) -> UnsafeMutableRawPointer? {
    let w = Int(width), h = Int(height)
    guard valid(w, h), let surface = IOSurfaceLookupFromMachPort(port),
          IOSurfaceGetWidth(surface) == w, IOSurfaceGetHeight(surface) == h,
          IOSurfaceGetPixelFormat(surface) == (hlg != 0 ? p010 : nv12),
          IOSurfaceGetPlaneCount(surface) == 2 else { return nil }
    var image: Unmanaged<CVPixelBuffer>?
    guard CVPixelBufferCreateWithIOSurface(nil, surface, nil, &image) == kCVReturnSuccess,
          let buffer = image?.takeRetainedValue(),
          matchesSurface(buffer, width: w, height: h, hlg: hlg != 0) else { return nil }
    return Unmanaged.passRetained(buffer).toOpaque()
}


// Enumeration must not create the global mixer. Decoder normalization can reach
// SurfaceMixer.shared before the first managed compositor probe.
final class MetalPreference: @unchecked Sendable {
    static let shared = MetalPreference()
    private let lock = NSLock()
    private var registryID: UInt64 = 0
    private var bound = false

    func select(_ id: UInt64) -> Bool {
        lock.withLock {
            if bound { return id == registryID }
            guard id == 0 || MTLCopyAllDevices().contains(where: { $0.registryID == id }) else { return false }
            registryID = id
            return true
        }
    }

    // Leave automatic codec selection to VideoToolbox unless explicitly selected.
    func bindCodecRegistryID() -> NSNumber? {
        lock.withLock {
            bound = true
            return registryID == 0 ? nil : NSNumber(value: registryID)
        }
    }

    func bind() -> MTLDevice? {
        lock.withLock {
            bound = true
            if registryID == 0 { return MTLCreateSystemDefaultDevice() }
            return MTLCopyAllDevices().first { $0.registryID == registryID }
        }
    }
}

// registryID is only stable while the service is registered. Persist the
// IOService path when available and resolve the current ID at startup.
private func deviceID(_ device: MTLDevice, _ output: UnsafeMutablePointer<CChar>, _ capacity: Int32) {
    let service = IOServiceGetMatchingService(0, IORegistryEntryIDMatching(device.registryID))
    if service != 0 {
        defer { IOObjectRelease(service) }
        if capacity >= 512 && IORegistryEntryGetPath(service, kIOServicePlane, output) == KERN_SUCCESS {
            return
        }
    }
    String(device.registryID, radix: 16).withCString { _ = strlcpy(output, $0, Int(capacity)) }
}

@_cdecl("hk_vt_metal_device_info")
public func metalDevice(_ index: Int32, _ name: UnsafeMutablePointer<CChar>,
                        _ path: UnsafeMutablePointer<CChar>, _ capacity: Int32) -> UInt64 {
    let devices = MTLCopyAllDevices()
    guard devices.indices.contains(Int(index)), capacity > 0 else { return 0 }
    let device = devices[Int(index)]
    device.name.withCString { _ = strlcpy(name, $0, Int(capacity)) }
    deviceID(device, path, capacity)
    return device.registryID
}

@_cdecl("hk_vt_select_metal_device")
public func selectMetalDevice(_ id: UInt64) -> Int32 {
    MetalPreference.shared.select(id) ? 1 : 0
}

// Each invocation owns one chroma pair and its 2x2 luma block. A separate compute
// pass per layer gives ordered blending without atomics or host-visible staging.
private final class SurfaceMixer: @unchecked Sendable {
    static let shared = try? SurfaceMixer()
    let queue: MTLCommandQueue
    let pipeline: MTLComputePipelineState
    let hlgPipeline: MTLComputePipelineState?
    private let lock = NSLock()
    private var cachedCanvas: MTLBuffer?
    private var preview: (MTLComputePipelineState, MTLBuffer)?

    // One lease per in-flight command buffer. Keep a single private canvas for steady-state mixing.
    private func acquireCanvas(_ size: Int) throws -> MTLBuffer {
        if let canvas = lock.withLock({ () -> MTLBuffer? in
            defer { cachedCanvas = nil }
            return cachedCanvas
        }), canvas.length == size { return canvas }
        guard size <= queue.device.maxBufferLength,
              let canvas = queue.device.makeBuffer(length: size, options: .storageModePrivate) else {
            throw EncoderError.invalidAccessUnit
        }
        return canvas
    }

    private init() throws {
        guard let device = MetalPreference.shared.bind(), let queue = device.makeCommandQueue() else {
            throw EncoderError.invalidAccessUnit
        }
        self.queue = queue
        let shader = """
        #include <metal_stdlib>
        using namespace metal;
        // config[0..7] = x, y, draw width, draw height, opacity, first, full range, 709.
        // config[8..13] = clip width, clip height, radius bits, alpha present, format, last.
        int coverage(constant int* config, device const uchar* mask, int2 pos, int sourceIndex) {
            int alpha = config[11] ? mask[sourceIndex] : 255;
            float radius = as_type<float>(config[10]);
            if (radius <= 0) return alpha;
            int2 size(config[8], config[9]);
            pos += ((size - int2(config[2], config[3])) / 2) & ~1;
            if (any(pos < 0) || any(pos >= size)) return 0;
            float2 d = radius - (float2(min(pos, size - 1 - pos)) + 0.5f);
            if (any(d <= 0)) return alpha;
            return int(alpha * saturate(radius + 0.5f - length(d)) + 0.5f);
        }
        kernel void overlay(texture2d<float, access::read> y [[texture(0)]],
                             texture2d<float, access::read> uv [[texture(1)]],
                             texture2d<float, access::read_write> outY [[texture(2)]],
                             texture2d<float, access::read_write> outUV [[texture(3)]],
                             constant int* config [[buffer(0)]], device const uchar* mask [[buffer(1)]],
                             uint2 id [[thread_position_in_grid]]) {
            if (id.x >= outUV.get_width() || id.y >= outUV.get_height()) return;
            int2 local = int2(id * 2) - int2(config[0],config[1]);
            int2 draw(config[2],config[3]);
            bool inside = all(local >= 0) && all(local < draw);
            if (!inside && !config[5]) return;
            int2 size(y.get_width(),y.get_height());
            int total = 0;
            int2 pos = inside ? local : int2(0);
            int2 color = int2(round(uv.read(uint2(pos * size / draw) / 2).rg * 255));
            if (config[6]) color = 16 + (color * 224 + 127) / 255;
            int delta = 0;
            if (config[7]) {
                int cb = color.x - 128, cr = color.y - 128;
                delta = (1627 * cb + 3141 * cr + 8192) >> 14;
                color = clamp(128 + ((int2(16218 * cb - 1813 * cr, -1187 * cb + 16112 * cr) + 8192) >> 14), 16, 240);
            }
            for (int j=0;j<4;j++) {
                int2 offset(j & 1, j >> 1);
                uint2 pixel = id * 2 + uint2(offset);
                int2 src = (pos + offset) * size / draw;
                int weight = inside ? coverage(config, mask, pos + offset, src.y * size.x + src.x) : 0;
                total += weight;
                int alpha = (weight * config[4] + 127) / 255;
                int value = int(round(y.read(uint2(src)).r * 255));
                if (config[6]) value = 16 + (value * 219 + 127) / 255;
                if (config[7]) value = clamp(value + delta, 16, 235);
                int prev = config[5] ? 16 : int(round(outY.read(pixel).r * 255));
                int result = (prev * (255-alpha) + value * alpha + 127) / 255;
                outY.write(float4(float(result)/255.f),pixel);
            }
            int alpha = (((total + 2) / 4) * config[4] + 127) / 255;
            int2 back = config[5] ? int2(128) : int2(round(outUV.read(id).rg * 255));
            int2 blend = (back * (255-alpha) + color * alpha + 127) / 255;
            outUV.write(float4(float2(blend)/255.f,0,0),id);
        }

        // Match P010HlgCompositor: blend in display light with SDR white at 203 nits.
        constant float3 bt2020 = float3(0.2627f, 0.6780f, 0.0593f);
        constant float a = 0.17883277f, b = 0.28466892f, c = 0.55991073f;

        float3 displayLight(float3 raw, int format) {
            bool hdr = format == 2;
            float3 codes = hdr ? floor(round(raw * 65535.f) / 64.f) : round(raw * 255.f);
            float3 yuv = hdr ? (codes - float3(64,512,512)) / float3(876,896,896)
                             : (codes - float3(16,128,128)) / float3(219,224,224);
            float3 k = hdr ? bt2020 : (format == 1 ? float3(0.2126f,0.7152f,0.0722f)
                                                   : float3(0.299f,0.587f,0.114f));
            float red = yuv.x + 2.f * (1.f - k.r) * yuv.z;
            float blue = yuv.x + 2.f * (1.f - k.b) * yuv.y;
            float3 signal = saturate(float3(red, (yuv.x - k.r * red - k.b * blue) / k.g, blue));
            if (hdr) {
                float3 scene = select(signal * signal / 3.f, (exp((signal - c) / a) + b) / 12.f, signal > 0.5f);
                return scene * pow(dot(scene,bt2020), 0.2f);
            }
            float3 linear = format == 3
                ? select(signal / 12.92f, pow((signal + 0.055f) / 1.055f, float3(2.4f)), signal > 0.04045f)
                : select(signal / 4.5f, pow((signal + 0.099f) / 1.099f, float3(1.f / 0.45f)), signal >= 0.081f);
            float3x3 to2020(float3(0.627404f,0.069097f,0.016391f), float3(0.329283f,0.919540f,0.088013f),
                            float3(0.043313f,0.011363f,0.895595f));
            return (to2020 * linear) * 0.203f;
        }

        float3 hlgSignal(float3 light) {
            float luma = dot(light,bt2020);
            if (luma <= 0) return float3(0);
            float3 scene = saturate(light / pow(luma, 1.f / 6.f));
            return select(sqrt(3.f * scene), a * log(max(12.f * scene - b, 1e-6f)) + c, scene > 1.f/12.f);
        }

        // A private RGB buffer preserves the four distinct chroma samples until the final pass.
        kernel void overlayHlg(texture2d<float, access::read> y [[texture(0)]],
                               texture2d<float, access::read> uv [[texture(1)]],
                               texture2d<float, access::write> outY [[texture(2)]],
                               texture2d<float, access::write> outUV [[texture(3)]],
                               constant int* config [[buffer(0)]], device const uchar* mask [[buffer(1)]],
                               device packed_float3* canvas [[buffer(2)]], uint2 id [[thread_position_in_grid]]) {
            if (id.x >= outUV.get_width() || id.y >= outUV.get_height()) return;
            int2 local = int2(id * 2) - int2(config[0],config[1]);
            int2 draw(config[2],config[3]), size(y.get_width(),y.get_height());
            bool inside = all(local >= 0) && all(local < draw);
            if (!inside && !config[5] && !config[13]) return;
            float3 sum = 0;
            for (int j=0;j<4;j++) {
                int2 offset(j & 1, j >> 1);
                uint2 pixel = id * 2 + uint2(offset);
                uint index = pixel.y * outY.get_width() + pixel.x;
                float3 light = config[5] ? float3(0) : float3(canvas[index]);
                if (inside) {
                    int2 pos = local + offset, src = pos * size / draw;
                    int alpha = coverage(config, mask, pos, src.y * size.x + src.x);
                    float3 raw = float3(y.read(uint2(src)).r, uv.read(uint2(src) / 2).rg);
                    light = mix(light, displayLight(raw, config[12]), float(alpha * config[4]) / 65025.f);
                }
                if (!config[13]) {
                    canvas[index] = packed_float3(light);
                    continue;
                }
                float3 signal = hlgSignal(light);
                sum += signal;
                float code = round(64.f + 876.f * dot(signal, bt2020));
                outY.write(float4(code * (64.f / 65535.f)), pixel);
            }
            if (config[13]) {
                float3 mean = sum * 0.25f;
                float2 chroma = (mean.br - dot(mean,bt2020)) / float2(1.8814f,1.4746f);
                float2 codes = round(clamp(512.f + 896.f * chroma,64.f,960.f));
                outUV.write(float4(codes * (64.f / 65535.f),0,0), id);
            }
        }
        """
        let library = try device.makeLibrary(source: shader, options: nil)
        guard let kernel = library.makeFunction(name: "overlay") else { throw EncoderError.invalidAccessUnit }
        pipeline = try device.makeComputePipelineState(function: kernel)
        hlgPipeline = library.makeFunction(name: "overlayHlg").flatMap { try? device.makeComputePipelineState(function: $0) }
    }

    private func previewResources(_ curves: UnsafeRawPointer) throws -> (MTLComputePipelineState, MTLBuffer) {
        try lock.withLock {
            if let preview { return preview }
            let shader = """
            #include <metal_stdlib>
            using namespace metal;

            float lookup(device const float* lut, float value) {
                return lut[uint(saturate(value) * 4095.f + 0.5f)];
            }

            kernel void previewHlg(texture2d<float, access::read> y [[texture(0)]],
                                   texture2d<float, access::read> uv [[texture(1)]],
                                   texture2d<float, access::write> outY [[texture(2)]],
                                   texture2d<float, access::write> outUV [[texture(3)]],
                                   device const float* lut [[buffer(3)]], uint2 id [[thread_position_in_grid]]) {
                if (id.x >= outUV.get_width() || id.y >= outUV.get_height()) return;
                float3 bt2020(0.2627f, 0.6780f, 0.0593f), bt601(0.299f, 0.587f, 0.114f);
                float2 chroma = (floor(round(uv.read(id).rg * 65535.f) / 64.f) - 512.f) / 896.f;
                float3 sum = 0;
                for (uint i = 0; i < 4; i++) {
                    uint2 p = id * 2 + uint2(i & 1, i >> 1);
                    float luma = (floor(round(y.read(p).r * 65535.f) / 64.f) - 64.f) / 876.f;
                    float r = luma + 1.4746f * chroma.y, b = luma + 1.8814f * chroma.x;
                    float g = (luma - bt2020.r * r - bt2020.b * b) / bt2020.g;
                    float3 light(lookup(lut, r), lookup(lut, g), lookup(lut, b));
                    light *= lookup(lut + 4096, dot(light, bt2020));
                    float3 signal(lookup(lut + 8192, dot(light, float3(1.6605f,-0.5876f,-0.0728f))),
                                  lookup(lut + 8192, dot(light, float3(-0.1246f,1.1329f,-0.0083f))),
                                  lookup(lut + 8192, dot(light, float3(-0.0182f,-0.1006f,1.1187f))));
                    sum += signal;
                    outY.write(float4(floor(16.5f + 219.f * dot(signal, bt601)) / 255.f), p);
                }
                float3 mean = sum * 0.25f;
                float2 code = 128.5f + 224.f * (mean.br - dot(mean, bt601)) / float2(1.772f,1.402f);
                outUV.write(float4(floor(clamp(code, 16.f, 240.f)) / 255.f, 0, 0), id);
            }
            """
            let device = queue.device
            let library = try device.makeLibrary(source: shader, options: nil)
            guard let kernel = library.makeFunction(name: "previewHlg"),
                  let buffer = device.makeBuffer(bytes: curves, length: 49152, options: .storageModeShared)
            else { throw EncoderError.invalidAccessUnit }
            let resources = (try device.makeComputePipelineState(function: kernel), buffer)
            preview = resources
            return resources
        }
    }

    func texture(_ image: CVPixelBuffer, _ plane: Int, writable: Bool) throws -> MTLTexture {
        guard let surface = CVPixelBufferGetIOSurface(image)?.takeUnretainedValue() else { throw EncoderError.invalidAccessUnit }
        let format: MTLPixelFormat = CVPixelBufferGetPixelFormatType(image) == p010
            ? (plane == 0 ? .r16Unorm : .rg16Unorm) : (plane == 0 ? .r8Unorm : .rg8Unorm)
        let descriptor = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: format,
            width: CVPixelBufferGetWidthOfPlane(image, plane), height: CVPixelBufferGetHeightOfPlane(image, plane), mipmapped: false)
        descriptor.storageMode = .shared
        descriptor.usage = writable ? [.shaderRead, .shaderWrite] : .shaderRead
        guard let texture = queue.device.makeTexture(descriptor: descriptor, iosurface: surface, plane: plane) else {
            throw EncoderError.invalidAccessUnit
        }
        return texture
    }

    func compose(_ width: Int, _ height: Int, _ count: Int, hlg: Bool = false, curves: UnsafeRawPointer? = nil,
                 _ layer: (Int) throws -> (CVPixelBuffer, SIMD16<Int32>, UnsafeRawPointer?)) throws -> CVPixelBuffer {
        let conversion = try curves.map { try previewResources($0) }
        guard let selected = conversion?.0 ?? (hlg ? hlgPipeline : pipeline) else { throw EncoderError.invalidAccessUnit }
        let output = try SurfacePool.shared.make(width, height, hlg)
        let canvas = hlg && count > 1 ? try acquireCanvas(width * height * 12) : nil
        defer { if let canvas { lock.withLock { cachedCanvas = canvas } } }
        let y = try texture(output, 0, writable: true), uv = try texture(output, 1, writable: true)
        guard let commands = queue.makeCommandBuffer() else { throw EncoderError.invalidAccessUnit }
        for index in 0..<count {
            var (image, config, alpha) = try layer(index)
            config[5] = index == 0 ? 1 : 0
            config[11] = alpha == nil ? 0 : 1
            config[13] = index == count - 1 ? 1 : 0
            let mask: MTLBuffer?
            if let alpha {
                let size = CVPixelBufferGetWidth(image) * CVPixelBufferGetHeight(image)
                guard let buffer = queue.device.makeBuffer(bytes: alpha, length: size, options: .storageModeShared)
                else { throw EncoderError.invalidAccessUnit }
                mask = buffer
            } else { mask = nil }
            let inputY = try texture(image, 0, writable: false), inputUV = try texture(image, 1, writable: false)
            guard let pass = commands.makeComputeCommandEncoder() else { throw EncoderError.invalidAccessUnit }
            pass.setComputePipelineState(selected)
            if let conversion { pass.setBuffer(conversion.1, offset: 0, index: 3) }
            // Metal requires all buffers bound even when the shader skips a mask or a single-layer canvas.
            var unused = SIMD4<Int32>()
            if let mask { pass.setBuffer(mask, offset: 0, index: 1) }
            else { pass.setBytes(&unused, length: 16, index: 1) }
            if hlg {
                if let canvas { pass.setBuffer(canvas, offset: 0, index: 2) }
                else { pass.setBytes(&unused, length: 16, index: 2) }
            }
            pass.setTexture(inputY, index: 0); pass.setTexture(inputUV, index: 1)
            pass.setTexture(y, index: 2); pass.setTexture(uv, index: 3)
            pass.setBytes(&config, length: MemoryLayout.size(ofValue: config), index: 0)
            pass.dispatchThreadgroups(MTLSize(width: (width + 15) / 16, height: (height + 15) / 16, depth: 1),
                                      threadsPerThreadgroup: MTLSize(width: 8, height: 8, depth: 1))
            pass.endEncoding()
        }
        commands.commit()
        commands.waitUntilCompleted()
        guard commands.status == .completed else { throw EncoderError.invalidAccessUnit }
        return output
    }
}

@_cdecl("hk_vt_surface_hlg_preview")
public func previewSurface(_ source: UnsafeMutableRawPointer, _ curves: UnsafeRawPointer, _ length: Int32) -> UnsafeMutableRawPointer? {
    let image = Unmanaged<CVPixelBuffer>.fromOpaque(source).takeUnretainedValue()
    let w = CVPixelBufferGetWidth(image), h = CVPixelBufferGetHeight(image)
    guard length == 3 * 4096 * 4, matchesSurface(image, width: w, height: h, hlg: true),
          let mixer = SurfaceMixer.shared else { return nil }
    return autoreleasepool {
        guard let output = try? mixer.compose(w, h, 1, curves: curves, { _ in (image, SIMD16<Int32>(), nil) })
        else { return nil }
        return Unmanaged.passRetained(output).toOpaque()
    }
}

func normalizedSurface(_ b: CVPixelBuffer, fullRange: Bool, bt709: Bool) throws -> CVPixelBuffer {
    if !fullRange && !bt709 { return b }
    guard let mixer = SurfaceMixer.shared else { throw EncoderError.invalidAccessUnit }
    let w = CVPixelBufferGetWidth(b), h = CVPixelBufferGetHeight(b)
    return try mixer.compose(w, h, 1) { _ in
        var config = SIMD16<Int32>()
        config.lowHalf = SIMD8<Int32>(0, 0, Int32(w), Int32(h), 255, 1, fullRange ? 1 : 0, bt709 ? 1 : 0)
        return (b, config, nil)
    }
}

@_cdecl("hk_vt_surface_device_id")
public func surfaceDeviceID(_ path: UnsafeMutablePointer<CChar>, _ capacity: Int32) -> UInt64 {
    guard let device = SurfaceMixer.shared?.queue.device, capacity > 0 else { return 0 }
    deviceID(device, path, capacity)
    return device.registryID
}

@_cdecl("hk_vt_surface_supported")
public func surfaceSupported() -> Int32 { SurfaceMixer.shared == nil ? 0 : 1 }

@_cdecl("hk_vt_surface_compose")
public func composeSurface(_ width: Int32, _ height: Int32, _ count: Int32,
    _ images: UnsafePointer<UnsafeMutableRawPointer>, _ layers: UnsafePointer<Int32>) -> UnsafeMutableRawPointer? {
    guard let mixer = SurfaceMixer.shared, (1...128).contains(count) else { return nil }
    return autoreleasepool {
        let output = try? mixer.compose(Int(width), Int(height), Int(count)) { index in
            let image = Unmanaged<CVPixelBuffer>.fromOpaque(images[index]).takeUnretainedValue()
            let layer = layers.advanced(by: index * 5)
            var config = SIMD16<Int32>()
            config.lowHalf = SIMD8<Int32>(layer[0], layer[1], layer[2], layer[3], layer[4], 0, 0, 0)
            return (image, config, nil)
        }
        guard let output else { return nil }
        return Unmanaged.passRetained(output).toOpaque()
    }
}

@_cdecl("hk_vt_surface_scenes_supported")
public func scenesSupported() -> Int32 { SurfaceMixer.shared?.hlgPipeline == nil ? 0 : 1 }

// The original five-integer ABI remains available to earlier SDKs. The extended layout
// also carries clip width/height, radius bits, VideoLayerFormat and alpha byte count.
@_cdecl("hk_vt_surface_compose_scene")
public func composeScene(_ width: Int32, _ height: Int32, _ hlg: Int32, _ count: Int32,
    _ images: UnsafePointer<UnsafeMutableRawPointer>, _ layers: UnsafePointer<Int32>,
    _ masks: UnsafePointer<UnsafeRawPointer?>) -> UnsafeMutableRawPointer? {
    guard let mixer = SurfaceMixer.shared, (1...128).contains(count) else { return nil }
    return autoreleasepool {
        let output = try? mixer.compose(Int(width), Int(height), Int(count), hlg: hlg != 0) { index in
            let image = Unmanaged<CVPixelBuffer>.fromOpaque(images[index]).takeUnretainedValue()
            let w = CVPixelBufferGetWidth(image), h = CVPixelBufferGetHeight(image)
            let layer = layers.advanced(by: index * 10)
            let mask = masks[index], format = layer[8]
            guard valid(w, h), valid(Int(layer[2]), Int(layer[3])), valid(Int(layer[5]), Int(layer[6])),
                  (0...3).contains(format), hlg != 0 || format == 0 || format == 3,
                  matchesSurface(image, width: w, height: h, hlg: format == 2),
                  layer[9] == (mask == nil ? 0 : w * h) else { throw EncoderError.invalidAccessUnit }
            var config = SIMD16<Int32>()
            config.lowHalf = SIMD8<Int32>(layer[0], layer[1], layer[2], layer[3], layer[4], 0, 0, 0)
            config.highHalf = SIMD8<Int32>(layer[5], layer[6], layer[7], 0, format, 0, 0, 0)
            return (image, config, mask)
        }
        guard let output else { return nil }
        return Unmanaged.passRetained(output).toOpaque()
    }
}
