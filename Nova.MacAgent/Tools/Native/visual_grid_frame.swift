import AppKit
import CoreGraphics
import Foundation

// Renders a crisp labeled 0..1000 x 0..1000 normalized coordinate grid onto a captured screen image
// so a multimodal vision model can pinpoint any button, thumbnail, or popup menu item accurately
// across any Retina/non-Retina macOS display resolution.

struct GridResult: Codable {
    let success: Bool
    let path: String?
    let logicalWidth: Int
    let logicalHeight: Int
    let error: String?
}

func emit(_ res: GridResult, code: Int32 = 0) -> Never {
    let enc = JSONEncoder()
    if let data = try? enc.encode(res), let s = String(data: data, encoding: .utf8) {
        print(s)
    } else {
        print("{\"success\":false,\"path\":null,\"logicalWidth\":0,\"logicalHeight\":0,\"error\":\"encode failed\"}")
    }
    exit(code)
}

guard CommandLine.arguments.count >= 3 else {
    emit(GridResult(success: false, path: nil, logicalWidth: 0, logicalHeight: 0, error: "Usage: visual_grid_frame.swift <input_img> <output_jpg>"), code: 1)
}

let inPath = CommandLine.arguments[1]
let outPath = CommandLine.arguments[2]

let mainBounds = CGDisplayBounds(CGMainDisplayID())
let logicalW = max(1, Int(mainBounds.width.rounded()))
let logicalH = max(1, Int(mainBounds.height.rounded()))

guard let srcImg = NSImage(contentsOfFile: inPath),
      let cgSrc = srcImg.cgImage(forProposedRect: nil, context: nil, hints: nil) else {
    emit(GridResult(success: false, path: nil, logicalWidth: logicalW, logicalHeight: logicalH, error: "Could not load captured image."), code: 1)
}

// Keep output sharp (max 1440px wide) so tiny icons and dropdown text are legible while staying compact (~120-220KB).
let maxW = 1440.0
let scale = min(1.0, maxW / Double(cgSrc.width))
let outW = max(320, Int((Double(cgSrc.width) * scale).rounded()))
let outH = max(200, Int((Double(cgSrc.height) * scale).rounded()))

guard let rep = NSBitmapImageRep(
    bitmapDataPlanes: nil,
    pixelsWide: outW,
    pixelsHigh: outH,
    bitsPerSample: 8,
    samplesPerPixel: 4,
    hasAlpha: true,
    isPlanar: false,
    colorSpaceName: .deviceRGB,
    bytesPerRow: 0,
    bitsPerPixel: 0
), let nsCtx = NSGraphicsContext(bitmapImageRep: rep) else {
    emit(GridResult(success: false, path: nil, logicalWidth: logicalW, logicalHeight: logicalH, error: "Could not allocate graphics context."), code: 1)
}

NSGraphicsContext.saveGraphicsState()
NSGraphicsContext.current = nsCtx
let cgCtx = nsCtx.cgContext
cgCtx.interpolationQuality = .high
cgCtx.draw(cgSrc, in: CGRect(x: 0, y: 0, width: outW, height: outH))

// Draw subtle 10x10 normalized coordinate grid (0..1000 in both axes; origin = top-left matching macOS click coordinates).
cgCtx.setLineWidth(1.0)
for step in stride(from: 100, to: 1000, by: 100) {
    let frac = CGFloat(step) / 1000.0
    let x = frac * CGFloat(outW)
    // Flip Y for AppKit bottom-left graphics coordinates so label 0 is at TOP and 1000 is at BOTTOM.
    let yFromBottom = (1.0 - frac) * CGFloat(outH)

    cgCtx.setStrokeColor(NSColor(calibratedRed: 0.0, green: 0.90, blue: 1.0, alpha: 0.34).cgColor)
    cgCtx.move(to: CGPoint(x: x, y: 0))
    cgCtx.addLine(to: CGPoint(x: x, y: CGFloat(outH)))
    cgCtx.move(to: CGPoint(x: 0, y: yFromBottom))
    cgCtx.addLine(to: CGPoint(x: CGFloat(outW), y: yFromBottom))
    cgCtx.strokePath()
}

let labelAttrs: [NSAttributedString.Key: Any] = [
    .font: NSFont.monospacedSystemFont(ofSize: 12, weight: .bold),
    .foregroundColor: NSColor(calibratedRed: 0.95, green: 0.99, blue: 1.0, alpha: 1.0)
]

func drawBadge(_ text: String, x: CGFloat, yFromBottom: CGFloat) {
    let ns = NSString(string: text)
    let sz = ns.size(withAttributes: labelAttrs)
    let rect = CGRect(x: x, y: yFromBottom, width: sz.width + 6, height: sz.height + 2)
    cgCtx.setFillColor(NSColor(calibratedRed: 0.05, green: 0.07, blue: 0.12, alpha: 0.78).cgColor)
    cgCtx.fill(rect)
    ns.draw(at: NSPoint(x: x + 3, y: yFromBottom + 1), withAttributes: labelAttrs)
}

// Top-edge X axis labels (100..900) and left-edge Y axis labels (100..900).
for step in stride(from: 100, to: 1000, by: 100) {
    let frac = CGFloat(step) / 1000.0
    let x = frac * CGFloat(outW)
    let yFromBottom = (1.0 - frac) * CGFloat(outH)
    drawBadge("\(step)", x: max(2, x - 14), yFromBottom: CGFloat(outH) - 18)
    drawBadge("\(step)", x: 4, yFromBottom: max(2, yFromBottom - 8))
}

NSGraphicsContext.restoreGraphicsState()

guard let jpegData = rep.representation(using: .jpeg, properties: [.compressionFactor: 0.80]) else {
    emit(GridResult(success: false, path: nil, logicalWidth: logicalW, logicalHeight: logicalH, error: "Could not encode JPEG."), code: 1)
}

do {
    try jpegData.write(to: URL(fileURLWithPath: outPath))
    emit(GridResult(success: true, path: outPath, logicalWidth: logicalW, logicalHeight: logicalH, error: nil))
} catch {
    emit(GridResult(success: false, path: nil, logicalWidth: logicalW, logicalHeight: logicalH, error: error.localizedDescription), code: 1)
}
