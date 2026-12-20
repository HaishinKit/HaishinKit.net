// File-layer H.264 decoder bridge migrated from Studio. No network, capture, or audio APIs.
#import <Foundation/Foundation.h>
#import <VideoToolbox/VideoToolbox.h>
#include <deque>
#include <vector>
#include <cstring>
#include <algorithm>
#include <stdexcept>
struct Frame { std::vector<uint8_t> pixels; int w, h; int64_t pts; };
struct Decoder {
    VTDecompressionSessionRef session = nullptr;
    CMVideoFormatDescriptionRef format = nullptr;
    std::vector<uint8_t> sps, pps;
    std::deque<Frame> frames;
    bool failed = false, draining = false;
    size_t queuedBytes = 0;
    int reorderDepth = 0;
    void close() {
        if (session) { VTDecompressionSessionInvalidate(session); CFRelease(session); session = nullptr; }
        if (format) { CFRelease(format); format = nullptr; }
    }
    ~Decoder() { close(); }
};
static void output(void *context, void *, OSStatus status, VTDecodeInfoFlags, CVImageBufferRef image, CMTime pts, CMTime) {
    auto &d = *(Decoder *)context;
    if (status || !image) { d.failed = true; return; }
    size_t w = CVPixelBufferGetWidth(image), h = CVPixelBufferGetHeight(image);
    if (!w || !h || w > 4096 || h > 4096 || d.frames.size() >= 32 || d.queuedBytes + w*h*4 > 256*1024*1024 || !CMTIME_IS_NUMERIC(pts)) { d.failed = true; return; }
    if (CVPixelBufferLockBaseAddress(image, kCVPixelBufferLock_ReadOnly)) { d.failed = true; return; }
    Frame f; f.w = (int)w; f.h = (int)h; f.pts = CMTimeConvertScale(pts, 10000000, kCMTimeRoundingMethod_Default).value;
    f.pixels.resize(w*h*4);
    auto src = (const uint8_t *)CVPixelBufferGetBaseAddress(image);
    size_t stride = CVPixelBufferGetBytesPerRow(image);
    for (size_t y=0; y<h; ++y) memcpy(f.pixels.data()+y*w*4, src+y*stride, w*4);
    CVPixelBufferUnlockBaseAddress(image, kCVPixelBufferLock_ReadOnly);
    d.queuedBytes += f.pixels.size();
    d.frames.push_back(std::move(f));
    std::stable_sort(d.frames.begin(), d.frames.end(), [](const Frame &a, const Frame &b) { return a.pts < b.pts; });
}
// H.264 Annex A caps the decoded picture buffer at 16 frames. Infer a
// conservative presentation reorder bound from level and coded macroblocks.
// This avoids assuming that callbacks arrive in display order, and does not
// enable asynchronous callbacks on the worker-owned decoder.
struct SpsBits {
    std::vector<uint8_t> bytes;
    size_t bit = 0;
    explicit SpsBits(const std::vector<uint8_t> &nal) {
        if (nal.size() > 4096) throw std::invalid_argument("SPS size");
        for (size_t i=1; i<nal.size(); ++i) {
            if (i>=3 && nal[i]==3 && nal[i-1]==0 && nal[i-2]==0) continue;
            bytes.push_back(nal[i]);
        }
    }
    uint32_t read(int count) {
        if (count<0 || count>31 || bit+(size_t)count>bytes.size()*8) throw std::invalid_argument("SPS bits");
        uint32_t value=0;
        while (count--) { value=(value<<1) | ((bytes[bit/8]>>(7-bit%8))&1); ++bit; }
        return value;
    }
    uint32_t ue() {
        int zeros=0;
        while (!read(1)) if (++zeros>24) throw std::invalid_argument("SPS code");
        return ((1u<<zeros)-1)+read(zeros);
    }
    int se() { uint32_t v=ue(); return v&1 ? (int)((v+1)/2) : -(int)(v/2); }
};
static int reorderBound(const std::vector<uint8_t> &sps) {
    SpsBits b(sps);
    int profile=b.read(8), constraints=b.read(8), level=b.read(8);
    b.ue();
    if (profile==66) return 0; // Baseline cannot contain B slices.
    if (profile==100 || profile==110 || profile==122 || profile==244 || profile==44 || profile==83 ||
        profile==86 || profile==118 || profile==128 || profile==138 || profile==139 || profile==134 || profile==135) {
        uint32_t chroma=b.ue();
        if (chroma>3) throw std::invalid_argument("SPS chroma");
        if (chroma==3) b.read(1);
        b.ue(); b.ue(); b.read(1);
        if (b.read(1)) for (int i=0;i<(chroma==3?12:8);++i) if (b.read(1)) {
            int last=8,next=8;
            for (int j=0;j<(i<6?16:64);++j) {
                if (next) next=(last+b.se()+256)%256;
                if (next) last=next;
            }
        }
    }
    b.ue();
    uint32_t order=b.ue();
    if (order==0) b.ue();
    else if (order==1) {
        b.read(1); b.se(); b.se(); uint32_t cycle=b.ue();
        if (cycle>255) throw std::invalid_argument("SPS cycle");
        while (cycle--) b.se();
    } else if (order!=2) throw std::invalid_argument("SPS POC");
    b.ue(); b.read(1);
    uint64_t width=1ull+b.ue(), height=1ull+b.ue();
    height *= 2-b.read(1);
    uint64_t mbs=width*height;
    if (!mbs) throw std::invalid_argument("SPS dimensions");
    if ((constraints&0x10) && (profile==44 || profile==86 || profile==100 || profile==110 || profile==122 || profile==244)) return 0;
    int dpb;
    switch (level) {
        case 10: dpb=396; break;
        case 11: dpb=(constraints&0x10)?396:900; break;
        case 12: case 13: case 20: dpb=2376; break;
        case 21: dpb=4752; break;
        case 22: case 30: dpb=8100; break;
        case 31: dpb=18000; break;
        case 32: dpb=20480; break;
        case 40: case 41: dpb=32768; break;
        case 42: dpb=34816; break;
        case 50: dpb=110400; break;
        case 51: case 52: dpb=184320; break;
        case 60: case 61: case 62: dpb=696320; break;
        default: return 16;
    }
    return (int)std::min<uint64_t>(16, std::max<uint64_t>(1, dpb/mbs));
}
extern "C" void *hk_vt_file_create() { return new Decoder(); }
extern "C" void hk_vt_file_free(void *p) { delete (Decoder *)p; }
extern "C" int hk_vt_file_reset(void *p) {
    auto &d = *(Decoder *)p; d.close(); d.frames.clear(); d.queuedBytes=0; d.reorderDepth=0; d.draining=false; d.sps.clear(); d.pps.clear(); d.failed=false; return 0;
}
extern "C" int hk_vt_file_push(void *p, const uint8_t *bytes, int size, int64_t pts, int64_t dts) {
    @autoreleasepool {
        auto &d = *(Decoder *)p;
        if (size <= 0 || size > 16*1024*1024 || d.failed) return -1;
        std::vector<uint8_t> packet;
        bool changed = false, hasSlice = false;
        // Access units contain Annex-B NAL units. Preserve complete slices and SEI.
        auto start = [&](int i) { return i+2<size && bytes[i]==0 && bytes[i+1]==0 && bytes[i+2]==1; };
        int pos=0;
        while (pos < size && !start(pos)) ++pos;
        while (pos < size) {
            int begin=pos+3, end=begin;
            while (end<size && !start(end)) ++end;
            int next=end;
            while (end>begin && bytes[end-1]==0) --end;
            if (end>begin) {
                int type=bytes[begin]&31;
                std::vector<uint8_t> nal(bytes+begin, bytes+end);
                if (type==7 || type==8) {
                    auto &dest=type==7?d.sps:d.pps;
                    if (dest!=nal) { dest=nal; changed=true; }
                } else if (type != 9 && type != 10 && type != 11 && type != 12) {
                    hasSlice |= type == 1 || type == 5;
                    uint32_t n=(uint32_t)nal.size();
                    packet.insert(packet.end(), {uint8_t(n>>24),uint8_t(n>>16),uint8_t(n>>8),uint8_t(n)});
                    packet.insert(packet.end(),nal.begin(),nal.end());
                }
            }
            pos=next;
        }
        if (changed) d.close();
        if (!d.session && !d.sps.empty() && !d.pps.empty()) {
            try { d.reorderDepth=std::max(d.reorderDepth,reorderBound(d.sps)); }
            catch (const std::invalid_argument &) { return -1; }
            const uint8_t *sets[]={d.sps.data(),d.pps.data()}; size_t sizes[]={d.sps.size(),d.pps.size()};
            if (CMVideoFormatDescriptionCreateFromH264ParameterSets(nullptr,2,sets,sizes,4,&d.format)) return -1;
            auto dimensions=CMVideoFormatDescriptionGetDimensions(d.format);
            if (dimensions.width<=0 || dimensions.height<=0 || dimensions.width>4096 || dimensions.height>4096) return -1;
            NSDictionary *attrs=@{(id)kCVPixelBufferPixelFormatTypeKey:@(kCVPixelFormatType_32BGRA)};
            VTDecompressionOutputCallbackRecord callback={output,&d};
            if (VTDecompressionSessionCreate(nullptr,d.format,nullptr,(__bridge CFDictionaryRef)attrs,&callback,&d.session)) return -1;
        }
        if (packet.empty() || !hasSlice) return 0;
        if (!d.session) return -1;
        CMBlockBufferRef block=nullptr; CMSampleBufferRef sample=nullptr;
        OSStatus status=CMBlockBufferCreateWithMemoryBlock(nullptr,nullptr,packet.size(),nullptr,nullptr,0,packet.size(),0,&block);
        if (!status) status=CMBlockBufferReplaceDataBytes(packet.data(),block,0,packet.size());
        CMSampleTimingInfo timing={kCMTimeInvalid,CMTimeMake(pts,10000000),CMTimeMake(dts,10000000)};
        size_t length=packet.size();
        if (!status) status=CMSampleBufferCreateReady(nullptr,block,d.format,1,1,&timing,1,&length,&sample);
        if (!status) status=VTDecompressionSessionDecodeFrame(d.session,sample,0,nullptr,nullptr);
        if (sample) CFRelease(sample); if (block) CFRelease(block);
        return status || d.failed ? -1:0;
    }
}
extern "C" int hk_vt_file_drain(void *p) {
    auto &d=*(Decoder *)p;
    d.draining=true;
    return !d.session || (!VTDecompressionSessionFinishDelayedFrames(d.session) && !d.failed) ? 0:-1;
}
extern "C" int hk_vt_file_read(void *p, uint8_t *data, int capacity, int *w, int *h, int64_t *pts) {
    auto &d=*(Decoder *)p;
    if (d.failed) return -1;
    if (d.frames.empty() || (!d.draining && d.frames.size()<=(size_t)d.reorderDepth)) return 0;
    const auto &f=d.frames.front(); *w=f.w; *h=f.h; *pts=f.pts;
    int size=(int)f.pixels.size();
    if (capacity<size) return size;
    memcpy(data,f.pixels.data(),size); d.queuedBytes-=f.pixels.size(); d.frames.pop_front(); return size;
}
