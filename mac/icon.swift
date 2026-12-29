// Disegna l'icona dell'app (bobina + onde NFC) in un PNG 1024x1024
import AppKit

let size = 1024
let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8,
                           samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                           colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)

func rgb(_ hex: Int) -> NSColor {
    NSColor(srgbRed: CGFloat(hex >> 16 & 255) / 255, green: CGFloat(hex >> 8 & 255) / 255,
            blue: CGFloat(hex & 255) / 255, alpha: 1)
}
func circle(_ x: CGFloat, _ y: CGFloat, _ r: CGFloat) -> NSBezierPath {
    NSBezierPath(ovalIn: NSRect(x: x - r, y: y - r, width: 2 * r, height: 2 * r))
}

let background = NSBezierPath(roundedRect: NSRect(x: 100, y: 100, width: 824, height: 824), xRadius: 186, yRadius: 186)
NSGradient(starting: rgb(0x2B3445), ending: rgb(0x10141D))!.draw(in: background, angle: -90)

let (cx, cy): (CGFloat, CGFloat) = (450, 470)
rgb(0x4A5468).setFill(); circle(cx, cy, 285).fill()
NSGradient(starting: rgb(0xFFB03A), ending: rgb(0xF0436A))!.draw(in: circle(cx, cy, 245), angle: -55)
NSColor.black.withAlphaComponent(0.13).setStroke()
for r in stride(from: CGFloat(128), to: 240, by: 22) {
    let ring = circle(cx, cy, r); ring.lineWidth = 6; ring.stroke()
}
rgb(0xE8ECF3).setFill(); circle(cx, cy, 108).fill()
rgb(0x161B26).setFill(); circle(cx, cy, 46).fill()

rgb(0x55E0C0).setStroke()
for (index, r) in [CGFloat(85), 150, 215].enumerated() {
    let arc = NSBezierPath()
    arc.appendArc(withCenter: NSPoint(x: 660, y: 670), radius: r, startAngle: 8, endAngle: 82)
    arc.lineWidth = 40 - CGFloat(index) * 3
    arc.lineCapStyle = .round
    arc.stroke()
}
try! rep.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: CommandLine.arguments[1]))
