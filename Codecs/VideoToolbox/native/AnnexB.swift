import Foundation

enum AnnexB {
    private static let startCode: [UInt8] = [0, 0, 0, 1]

    // Based on HaishinKit.swift's ISOTypeBufferUtil.toByteStream().
    static func convert(_ bytes: Data, lengthSize: Int, parameterSets: [Data]) throws -> Data {
        guard [1, 2, 4].contains(lengthSize), !bytes.isEmpty else {
            throw EncoderError.invalidAccessUnit
        }
        var output = Data()
        for parameterSet in parameterSets {
            output.append(contentsOf: startCode)
            output.append(parameterSet)
        }
        var offset = bytes.startIndex
        while offset < bytes.endIndex {
            guard bytes.endIndex - offset >= lengthSize else {
                throw EncoderError.invalidAccessUnit
            }
            let length = bytes[offset..<(offset + lengthSize)].reduce(0) { ($0 << 8) | Int($1) }
            offset += lengthSize
            guard length > 0, length <= bytes.endIndex - offset else {
                throw EncoderError.invalidAccessUnit
            }
            output.append(contentsOf: startCode)
            output.append(bytes[offset..<(offset + length)])
            offset += length
        }
        return output
    }
}

extension AnnexB {
    static func split(_ data: Data) throws -> [Data] {
        let bytes = [UInt8](data)
        var starts: [(Int, Int)] = []
        var i = 0
        while i + 2 < bytes.count {
            if bytes[i] == 0 && bytes[i + 1] == 0 {
                if bytes[i + 2] == 1 { starts.append((i, 3)); i += 3; continue }
                if i + 3 < bytes.count && bytes[i + 2] == 0 && bytes[i + 3] == 1 {
                    starts.append((i, 4)); i += 4; continue
                }
            }
            i += 1
        }
        guard let first = starts.first, bytes[..<first.0].allSatisfy({ $0 == 0 }) else {
            throw EncoderError.invalidAccessUnit
        }
        return try starts.enumerated().map { index, start in
            let begin = start.0 + start.1
            var end = index + 1 < starts.count ? starts[index + 1].0 : bytes.count
            while end > begin && bytes[end - 1] == 0 { end -= 1 }
            guard end > begin else { throw EncoderError.invalidAccessUnit }
            return Data(bytes[begin..<end])
        }
    }
}
