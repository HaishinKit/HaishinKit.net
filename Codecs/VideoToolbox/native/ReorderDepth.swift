import Foundation

// H.264/HEVC decoder output callbacks can arrive in decode order. Bound the presentation queue
// using SPS reorder limits. AVC without a VUI restriction conservatively retains 16 frames.
enum ReorderDepth {
    static func read(_ sps: Data, hevc: Bool, hlg: Bool = false) throws -> Int {
        guard sps.count >= (hevc ? 3 : 4) else { throw EncoderError.invalidAccessUnit }
        if !hevc { return try avc(sps) }
        var bits = Bits(sps.dropFirst(2))
        _ = try bits.read(4)
        let layers = try bits.read(3)
        _ = try bits.read(1)
        let profile = try bits.read(8) // general_profile_space, tier_flag, profile_idc
        let compatibility = try bits.read(3) // profile compatibility flags 0...2
        if hlg && ((profile >> 6) != 0 || ((profile & 31) != 2 && (compatibility & 1) == 0)) {
            throw EncoderError.status(-2)
        }
        try bits.skip(85) // remaining general_profile_tier_level
        var profiles: [Bool] = [], levels: [Bool] = []
        for _ in 0..<layers {
            profiles.append(try bits.read(1) != 0)
            levels.append(try bits.read(1) != 0)
        }
        if layers > 0 { try bits.skip((8 - layers) * 2) }
        for i in 0..<layers {
            if profiles[i] { try bits.skip(88) }
            if levels[i] { try bits.skip(8) }
        }
        _ = try bits.ue() // sps_seq_parameter_set_id
        let chroma = try bits.ue()
        guard chroma <= 3 else { throw EncoderError.invalidAccessUnit }
        if chroma == 3 { _ = try bits.read(1) }
        _ = try bits.ue(); _ = try bits.ue() // width, height
        if try bits.read(1) != 0 { for _ in 0..<4 { _ = try bits.ue() } }
        let luma = try bits.ue(), chromaDepth = try bits.ue()
        if hlg && (chroma != 1 || luma != 2 || chromaDepth != 2) { throw EncoderError.status(-2) }
        _ = try bits.ue() // log2_max_pic_order_cnt_lsb_minus4
        let allLayers = try bits.read(1) != 0
        var depth = 0
        for _ in (allLayers ? 0 : layers)...layers {
            let buffering = try bits.ue()
            let reorder = try bits.ue()
            _ = try bits.ue()
            guard buffering <= 15, reorder <= buffering else { throw EncoderError.status(-2) }
            depth = max(depth, reorder)
        }
        return depth
    }

    private static func avc(_ sps: Data) throws -> Int {
        var bits = Bits(sps.dropFirst())
        let profile = try bits.read(8)
        if profile == 66 { return 0 } // Baseline forbids B pictures.
        try bits.skip(16) // constraint flags and level_idc
        _ = try bits.ue()
        if [100, 110, 122, 244, 44, 83, 86, 118, 128, 138, 139, 134, 135].contains(profile) {
            let chroma = try bits.ue()
            guard chroma <= 3 else { throw EncoderError.invalidAccessUnit }
            if chroma == 3 { try bits.skip(1) }
            _ = try bits.ue(); _ = try bits.ue()
            try bits.skip(1)
            if try bits.read(1) != 0 {
                for index in 0..<(chroma == 3 ? 12 : 8) where try bits.read(1) != 0 {
                    var last = 8, next = 8
                    for _ in 0..<(index < 6 ? 16 : 64) {
                        if next != 0 {
                            let delta = try bits.se()
                            guard (-128...127).contains(delta) else { throw EncoderError.invalidAccessUnit }
                            next = (last + delta + 256) % 256
                        }
                        if next != 0 { last = next }
                    }
                }
            }
        }
        _ = try bits.ue() // log2_max_frame_num_minus4
        let poc = try bits.ue()
        if poc == 0 { _ = try bits.ue() }
        else if poc == 1 {
            try bits.skip(1)
            _ = try bits.se(); _ = try bits.se()
            let cycle = try bits.ue()
            guard cycle <= 255 else { throw EncoderError.invalidAccessUnit }
            for _ in 0..<cycle { _ = try bits.se() }
        } else if poc != 2 { throw EncoderError.invalidAccessUnit }
        _ = try bits.ue() // max_num_ref_frames
        try bits.skip(1)
        _ = try bits.ue(); _ = try bits.ue() // coded geometry
        if try bits.read(1) == 0 { try bits.skip(1) }
        try bits.skip(1)
        if try bits.read(1) != 0 { for _ in 0..<4 { _ = try bits.ue() } }
        guard try bits.read(1) != 0 else { return 16 } // vui_parameters_present_flag
        if try bits.read(1) != 0, try bits.read(8) == 255 { try bits.skip(32) }
        if try bits.read(1) != 0 { try bits.skip(1) }
        if try bits.read(1) != 0 {
            try bits.skip(4)
            if try bits.read(1) != 0 { try bits.skip(24) }
        }
        if try bits.read(1) != 0 { _ = try bits.ue(); _ = try bits.ue() }
        if try bits.read(1) != 0 { try bits.skip(65) }
        let nalHrd = try bits.read(1) != 0
        if nalHrd { try hrd(&bits) }
        let vclHrd = try bits.read(1) != 0
        if vclHrd { try hrd(&bits) }
        if nalHrd || vclHrd { try bits.skip(1) }
        try bits.skip(1)
        guard try bits.read(1) != 0 else { return 16 } // bitstream_restriction_flag
        try bits.skip(1)
        for _ in 0..<4 { _ = try bits.ue() }
        let reorder = try bits.ue(), buffering = try bits.ue()
        guard buffering <= 16, reorder <= buffering else { throw EncoderError.status(-2) }
        return reorder
    }

    private static func hrd(_ bits: inout Bits) throws {
        let count = try bits.ue()
        guard count <= 31 else { throw EncoderError.invalidAccessUnit }
        try bits.skip(8)
        for _ in 0...count { _ = try bits.ue(); _ = try bits.ue(); try bits.skip(1) }
        try bits.skip(20)
    }

    private struct Bits {

        let bytes: [UInt8]
        var position = 0
        init(_ nal: Data.SubSequence) {
            var rbsp: [UInt8] = [], zeros = 0
            for byte in nal {
                if zeros >= 2 && byte == 3 { zeros = 0; continue }
                rbsp.append(byte)
                zeros = byte == 0 ? zeros + 1 : 0
            }
            bytes = rbsp
        }
        mutating func read(_ count: Int) throws -> Int {
            guard count <= 31, position + count <= bytes.count * 8 else { throw EncoderError.invalidAccessUnit }
            var value = 0
            for _ in 0..<count {
                value = value << 1 | Int((bytes[position / 8] >> (7 - position % 8)) & 1)
                position += 1
            }
            return value
        }
        mutating func skip(_ count: Int) throws {
            guard position + count <= bytes.count * 8 else { throw EncoderError.invalidAccessUnit }
            position += count
        }
        mutating func se() throws -> Int {
            let value = try ue()
            return value % 2 == 0 ? -(value / 2) : (value + 1) / 2
        }
        mutating func ue() throws -> Int {
            var zeros = 0
            while try read(1) == 0 {
                zeros += 1
                guard zeros <= 24 else { throw EncoderError.invalidAccessUnit }
            }
            return (1 << zeros) - 1 + (try read(zeros))
        }
    }
}
