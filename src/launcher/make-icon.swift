// Renders AppIcon.iconset (16..1024) from the game's own vector glyph (Logo_white.svg),
// in the style of the official Windows icon: blue gradient tile, white hex glyph.
// usage: swift make-icon.swift <Logo_white.svg> <out.iconset>
import AppKit

let args = CommandLine.arguments
let glyph = NSImage(contentsOfFile: args[1])!
let outDir = URL(fileURLWithPath: args[2])
try? FileManager.default.createDirectory(at: outDir, withIntermediateDirectories: true)

func render(_ px: Int) -> Data {
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: px, pixelsHigh: px, bitsPerSample: 8,
                               samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                               colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
    let s = CGFloat(px) / 1024
    // macOS icon grid: 824pt tile centred in 1024, continuous-ish corner radius
    let tile = NSRect(x: 100 * s, y: 100 * s, width: 824 * s, height: 824 * s)
    let path = NSBezierPath(roundedRect: tile, xRadius: 186 * s, yRadius: 186 * s)

    // drop shadow under the tile
    NSGraphicsContext.saveGraphicsState()
    let sh = NSShadow(); sh.shadowColor = NSColor.black.withAlphaComponent(0.35)
    sh.shadowOffset = NSSize(width: 0, height: -10 * s); sh.shadowBlurRadius = 24 * s; sh.set()
    NSColor(srgbRed: 0.16, green: 0.42, blue: 1, alpha: 1).setFill(); path.fill()
    NSGraphicsContext.restoreGraphicsState()

    // official gradient: deep blue (top) -> cyan (bottom)
    NSGraphicsContext.saveGraphicsState()
    path.addClip()
    NSGradient(colors: [NSColor(srgbRed: 0.24, green: 0.33, blue: 1.00, alpha: 1),
                        NSColor(srgbRed: 0.16, green: 0.55, blue: 1.00, alpha: 1),
                        NSColor(srgbRed: 0.10, green: 0.82, blue: 1.00, alpha: 1)])!
        .draw(in: tile, angle: -90)
    // soft top highlight
    NSGradient(colors: [NSColor.white.withAlphaComponent(0.18), NSColor.white.withAlphaComponent(0)])!
        .draw(in: NSRect(x: tile.minX, y: tile.midY, width: tile.width, height: tile.height / 2), angle: -90)
    NSGraphicsContext.restoreGraphicsState()

    // glyph (24x26 viewBox) centred, ~52% of the tile width
    let gw = 824 * s * 0.52, gh = gw * 26 / 24
    let gRect = NSRect(x: 512 * s - gw / 2, y: 512 * s - gh / 2, width: gw, height: gh)
    NSGraphicsContext.saveGraphicsState()
    let gs = NSShadow(); gs.shadowColor = NSColor(srgbRed: 0, green: 0.1, blue: 0.4, alpha: 0.35)
    gs.shadowOffset = NSSize(width: 0, height: -6 * s); gs.shadowBlurRadius = 14 * s; gs.set()
    glyph.draw(in: gRect)
    NSGraphicsContext.restoreGraphicsState()

    NSGraphicsContext.restoreGraphicsState()
    return rep.representation(using: .png, properties: [:])!
}

for (name, px) in [("16x16", 16), ("16x16@2x", 32), ("32x32", 32), ("32x32@2x", 64),
                   ("128x128", 128), ("128x128@2x", 256), ("256x256", 256), ("256x256@2x", 512),
                   ("512x512", 512), ("512x512@2x", 1024)] {
    try! render(px).write(to: outDir.appendingPathComponent("icon_\(name).png"))
}
