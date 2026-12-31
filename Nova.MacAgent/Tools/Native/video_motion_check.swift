import AppKit
import AVFoundation
import CoreGraphics
import Foundation

// Local, privacy-preserving video motion + 4-frame storyboard extractor:
// - Samples 4 evenly-spaced frames from a short screen recording (<= 10s).
// - Computes local pixel-change motion percentage in memory (0 cloud tokens).
// - When an optional second argument <storyboard_output.jpg> is provided, renders a compact
//   2x2 timestamped storyboard JPEG (1280x760) so a vision model can see progression over time
//   (loading -> paused -> playing -> error) and decide the next action.

struct MotionResult: Codable {
    let success: Bool
    let moving: Bool
    let framesChecked: Int
    let maxDeltaPercent: Double
    let durationSeconds: Double
    let frameTimestamps: [Double]
    let storyboardPath: String?
    let error: String?
}

func emit(_ res: MotionResult, code: Int32 = 0) -> Never {
    let enc = JSONEncoder()
    if let data = try? enc.encode(res), let s = String(data: data, encoding: .utf8) {
        print(s)
    } else {
        print("{\"success\":false,\"moving\":false,\"framesChecked\":0,\"maxDeltaPercent\":0,\"durationSeconds\":0,\"frameTimestamps\":[],\"storyboardPath\":null,\"error\":\"encode failed\"}")
    }
    exit(code)
}

guard CommandLine.arguments.count >= 2 else {
    emit(MotionResult(
        success: false, moving: false, framesChecked: 0, maxDeltaPercent: 0,
        durationSeconds: 0, frameTimestamps: [], storyboardPath: nil,
        error: "Usage: video_motion_check.swift <video_path> [storyboard_output.jpg]"), code: 1)
}

let path = CommandLine.arguments[1]
let storyboardOut = CommandLine.arguments.count >= 3 && !CommandLine.arguments[2].isEmpty
    ? CommandLine.arguments[2]
    : nil

let url = URL(fileURLWithPath: path)
guard FileManager.default.fileExists(atPath: path) else {
    emit(MotionResult(
        success: false, moving: false, framesChecked: 0, maxDeltaPercent: 0,
        durationSeconds: 0, frameTimestamps: [], storyboardPath: nil,
        error: "Video file not found."), code: 1)
}

let asset = AVURLAsset(url: url)
let duration = CMTimeGetSeconds(asset.duration)
guard duration.isFinite, duration > 0.2 else {
    emit(MotionResult(
        success: false, moving: false, framesChecked: 0, maxDeltaPercent: 0,
        durationSeconds: 0, frameTimestamps: [], storyboardPath: nil,
        error: "Video duration too short or unreadable."), code: 1)
}

let generator = AVAssetImageGenerator(asset: asset)
generator.appliesPreferredTrackTransform = true
generator.maximumSize = CGSize(width: 1280, height: 832)
generator.requestedTimeToleranceBefore = CMTime(seconds: 0.2, preferredTimescale: 600)
generator.requestedTimeToleranceAfter = CMTime(seconds: 0.2, preferredTimescale: 600)

let grayWidth = 64
let grayHeight = 36
let sampleFractions: [Double] = [0.08, 0.36, 0.65, 0.94]

func grayscaleBytes(from image: CGImage) -> [UInt8]? {
    var buffer = [UInt8](repeating: 0, count: grayWidth * grayHeight)
    let colorSpace = CGColorSpaceCreateDeviceGray()
    guard let ctx = CGContext(
        data: &buffer,
        width: grayWidth,
        height: grayHeight,
        bitsPerComponent: 8,
        bytesPerRow: grayWidth,
        space: colorSpace,
        bitmapInfo: CGImageAlphaInfo.none.rawValue
    ) else { return nil }
    ctx.interpolationQuality = .low
    ctx.draw(image, in: CGRect(x: 0, y: 0, width: grayWidth, height: grayHeight))
    return buffer
}

var grayFrames: [[UInt8]] = []
var cgFrames: [(image: CGImage, time: Double)] = []
var timestamps: [Double] = []

for frac in sampleFractions {
    let reqSec = max(0.0, min(duration - 0.02, duration * frac))
    let t = CMTime(seconds: reqSec, preferredTimescale: 600)
    var actual = CMTime.zero
    if let cg = try? generator.copyCGImage(at: t, actualTime: &actual),
       let bytes = grayscaleBytes(from: cg) {
        let actualSec = CMTimeGetSeconds(actual)
        let ts = (actualSec.isFinite && actualSec >= 0 ? actualSec : reqSec)
        let roundedTs = (ts * 10).rounded() / 10
        grayFrames.append(bytes)
        cgFrames.append((cg, roundedTs))
        timestamps.append(roundedTs)
    }
}

guard grayFrames.count >= 2 else {
    emit(MotionResult(
        success: false, moving: false, framesChecked: grayFrames.count, maxDeltaPercent: 0,
        durationSeconds: (duration * 10).rounded() / 10, frameTimestamps: timestamps,
        storyboardPath: nil, error: "Could not extract at least 2 frames."), code: 1)
}

// Compute fraction of pixels that changed by >= 14 gray levels between consecutive frames.
var maxChangedPct = 0.0
let totalPixels = Double(grayWidth * grayHeight)
for i in 1..<grayFrames.count {
    let prev = grayFrames[i - 1]
    let curr = grayFrames[i]
    var changed = 0
    for p in 0..<prev.count {
        let diff = abs(Int(curr[p]) - Int(prev[p]))
        if diff >= 14 { changed += 1 }
    }
    let pct = (Double(changed) / totalPixels) * 100.0
    if pct > maxChangedPct { maxChangedPct = pct }
}

func renderStoryboard(frames: [(image: CGImage, time: Double)], to outPath: String) -> String? {
    let cols = 2
    let rows = 2
    let tileW = 640
    let tileH = 360
    let headerH = 24
    let pad = 6
    let canvasW = cols * tileW + (cols + 1) * pad
    let canvasH = rows * (tileH + headerH) + (rows + 1) * pad

    guard let rep = NSBitmapImageRep(
        bitmapDataPlanes: nil,
        pixelsWide: canvasW,
        pixelsHigh: canvasH,
        bitsPerSample: 8,
        samplesPerPixel: 4,
        hasAlpha: true,
        isPlanar: false,
        colorSpaceName: .deviceRGB,
        bytesPerRow: 0,
        bitsPerPixel: 0
    ), let nsCtx = NSGraphicsContext(bitmapImageRep: rep) else {
        return nil
    }

    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = nsCtx
    let cgCtx = nsCtx.cgContext

    // Dark canvas background.
    cgCtx.setFillColor(NSColor(calibratedRed: 0.08, green: 0.08, blue: 0.10, alpha: 1.0).cgColor)
    cgCtx.fill(CGRect(x: 0, y: 0, width: canvasW, height: canvasH))

    let textAttrs: [NSAttributedString.Key: Any] = [
        .font: NSFont.monospacedSystemFont(ofSize: 13, weight: .semibold),
        .foregroundColor: NSColor.white
    ]

    for idx in 0..<min(4, frames.count) {
        let col = idx % cols
        let rowFromTop = idx / cols
        // AppKit/CG coordinates have origin at bottom-left.
        let cellX = pad + col * (tileW + pad)
        let cellBottomY = canvasH - pad - (rowFromTop + 1) * (tileH + headerH) - rowFromTop * pad
        let headerRect = CGRect(x: cellX, y: cellBottomY + tileH, width: tileW, height: headerH)
        let imageRect = CGRect(x: cellX, y: cellBottomY, width: tileW, height: tileH)

        // Header bar with frame index + timestamp.
        cgCtx.setFillColor(NSColor(calibratedRed: 0.15, green: 0.17, blue: 0.22, alpha: 1.0).cgColor)
        cgCtx.fill(headerRect)

        let label = String(format: "Frame %d  (t = %.1fs)", idx + 1, frames[idx].time)
        (label as NSString).draw(at: NSPoint(x: cellX + 8, y: cellBottomY + tileH + 4), withAttributes: textAttrs)

        // Fit image preserving aspect ratio inside tile.
        let img = frames[idx].image
        let srcW = Double(img.width)
        let srcH = Double(img.height)
        let scale = min(Double(tileW) / max(1.0, srcW), Double(tileH) / max(1.0, srcH))
        let drawW = srcW * scale
        let drawH = srcH * scale
        let drawX = Double(cellX) + (Double(tileW) - drawW) / 2.0
        let drawY = Double(cellBottomY) + (Double(tileH) - drawH) / 2.0

        cgCtx.setFillColor(NSColor.black.cgColor)
        cgCtx.fill(imageRect)
        cgCtx.interpolationQuality = .medium
        cgCtx.draw(img, in: CGRect(x: drawX, y: drawY, width: drawW, height: drawH))
    }

    NSGraphicsContext.restoreGraphicsState()

    let isPng = outPath.lowercased().hasSuffix(".png")
    let data = isPng
        ? rep.representation(using: .png, properties: [:])
        : rep.representation(using: .jpeg, properties: [.compressionFactor: 0.80])
    guard let outData = data else { return nil }
    do {
        try outData.write(to: URL(fileURLWithPath: outPath), options: .atomic)
        return outPath
    } catch {
        return nil
    }
}

var savedStoryboard: String? = nil
if let outPath = storyboardOut {
    savedStoryboard = renderStoryboard(frames: cgFrames, to: outPath)
}

// At least 1.5% of screen pixels changing across frames indicates active motion/playback
// (a blinking text cursor alone is < 0.1%).
let moving = maxChangedPct >= 1.5
let roundedPct = (maxChangedPct * 100).rounded() / 100
let roundedDur = (duration * 10).rounded() / 10

emit(MotionResult(
    success: true,
    moving: moving,
    framesChecked: grayFrames.count,
    maxDeltaPercent: roundedPct,
    durationSeconds: roundedDur,
    frameTimestamps: timestamps,
    storyboardPath: savedStoryboard,
    error: nil
))
