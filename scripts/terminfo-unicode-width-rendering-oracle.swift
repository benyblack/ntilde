// Independently sample the pinned CoreText vector outlines. PingFang stores its
// outlines in Apple-specific tables, so it cannot use the fontTools glyf reader.
import CoreGraphics
import CoreText
import CryptoKit
import Foundation

struct Face: Encodable {
    let family: String
    let postscript: String
    let version: String
    let collection: String
    let collectionSha256: String
    let index: Int
    let tables: [String: String]
    let variations: [String: Double]
}

struct Outline: Encodable {
    let face: String
    let text: String
    let glyph: CGGlyph
    let originX: Int
    let yFromBaseline: Int
    let width: Int
    let height: Int
    let mask: [String]
}

struct Oracle: Encodable {
    let schemaVersion = 1
    let sizeDip: Int
    let primary: Face
    let fallback: Face
    let specimens: [String: Outline]
}

let size = 26

func digest(_ data: Data) -> String {
    SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
}

func tag(_ name: String) -> UInt32 {
    name.utf8.reduce(0) { ($0 << 8) | UInt32($1) }
}

func load(_ postscript: String, index: Int, at collection: String, sha256: String) throws -> (CTFont, Face) {
    let url = URL(fileURLWithPath: collection)
    let font = CTFontCreateWithName(postscript as CFString, CGFloat(size), nil)
    guard digest(try Data(contentsOf: url, options: .mappedIfSafe)) == sha256,
          CTFontCopyPostScriptName(font) as String == postscript,
          (CTFontCopyAttribute(font, kCTFontURLAttribute) as? URL)?.standardizedFileURL == url,
          let version = CTFontCopyName(font, kCTFontVersionNameKey) else {
        throw CocoaError(.fileReadCorruptFile)
    }
    var tables: [String: String] = [:]
    for name in ["name", "cmap", "glyf", "GSUB", "morx"] {
        if let bytes = CTFontCopyTable(font, tag(name), []), CFDataGetLength(bytes) <= 4 * 1024 * 1024 {
            tables[name] = digest(bytes as Data)
        }
    }
    let coordinates = CTFontCopyVariation(font) as? [NSNumber: NSNumber] ?? [:]
    let variations = Dictionary(uniqueKeysWithValues: coordinates.map { ($0.key.stringValue, $0.value.doubleValue) })
    let face = Face(family: CTFontCopyFamilyName(font) as String, postscript: postscript, version: version as String,
                    collection: collection, collectionSha256: sha256, index: index, tables: tables, variations: variations)
    return (font, face)
}

func outline(_ text: String, expected: CGGlyph, in font: CTFont, face: String) throws -> Outline {
    var character = text.utf16.first!
    var glyph: CGGlyph = 0
    guard CTFontGetGlyphsForCharacters(font, &character, &glyph, 1), glyph == expected,
          let path = CTFontCreatePathForGlyph(font, glyph, nil) else { throw CocoaError(.fileReadCorruptFile) }

    // Sample a fixed logical-pixel grid with 16 independent subpixel points per pixel.
    let x0 = -4, y0 = -26, width = 36, height = 33
    let bounds = CGRect(x: x0, y: -y0 - height, width: width, height: height)
    guard bounds.contains(path.boundingBoxOfPath) else { throw CocoaError(.fileReadCorruptFile) }
    let offsets: [CGFloat] = [0.125, 0.375, 0.625, 0.875]
    let mask = (y0..<(y0 + height)).map { y in
        (x0..<(x0 + width)).map { x in
            var inside = 0
            for dy in offsets {
                for dx in offsets where path.contains(CGPoint(x: CGFloat(x) + dx, y: -(CGFloat(y) + dy))) {
                    inside += 1
                }
            }
            return String(inside, radix: 17)
        }.joined()
    }
    return Outline(face: face, text: text, glyph: glyph, originX: x0, yFromBaseline: y0, width: width, height: height, mask: mask)
}

func report() throws -> Oracle {
    let (menlo, primary) = try load("Menlo-Regular", index: 0, at: "/System/Library/Fonts/Menlo.ttc",
                                   sha256: "f2d400484a6aace67980730ec0a9ef24ce9e535a2604f118e6fdc2510021b85f")
    let (pingFang, fallback) = try load("PingFangSC-Regular", index: 20,
                                       at: "/System/Library/PrivateFrameworks/FontServices.framework/Resources/Reserved/PingFangUI.ttc",
                                       sha256: "39d42acd292ed5c9de5cf185b54a3c460630d610a718ed84c9e4f148e226f890")
    return Oracle(sizeDip: size, primary: primary, fallback: fallback, specimens: [
        "cjk": try outline("中", expected: 183, in: pingFang, face: "fallback"),
        "circle": try outline("●", expected: 2443, in: menlo, face: "primary"),
        "seed": try outline("A", expected: 36, in: menlo, face: "primary"),
        "left": try outline("L", expected: 47, in: menlo, face: "primary"),
        "right": try outline("X", expected: 59, in: menlo, face: "primary"),
    ])
}

let encoder = JSONEncoder()
encoder.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
let output = try encoder.encode(report()) + Data([10])
if CommandLine.arguments.count == 3 && CommandLine.arguments[1] == "--check" {
    let retained = try Data(contentsOf: URL(fileURLWithPath: CommandLine.arguments[2]))
    guard output == retained else { throw CocoaError(.fileReadCorruptFile) }
} else if CommandLine.arguments.count == 1 {
    FileHandle.standardOutput.write(output)
} else {
    throw CocoaError(.fileReadInvalidFileName)
}
