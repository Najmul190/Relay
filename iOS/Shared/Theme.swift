import SwiftUI
import UIKit

enum RelayTheme {
    // Verified WCAG AA dark studio tokens matching Windows RelayWindow
    static let canvas = Color(hex: 0x0E0F10)
    static let surface = Color(hex: 0x161819)
    static let elevated = Color(hex: 0x1E2123)
    static let hairline = Color(hex: 0x2A2E31)
    static let controlBorder = Color(hex: 0x666F75)
    static let primaryText = Color(hex: 0xF2F4F3)
    static let secondaryText = Color(hex: 0xA1A8A5)
    static let mutedText = Color(hex: 0x8A928E)
    static let accent = Color(hex: 0x256B4E)
    static let accentPressed = Color(hex: 0x1F5C42)
    static let accentSignal = Color(hex: 0x52B788)
    static let destructive = Color(hex: 0xF08080)
    static let destructiveBg = Color(hex: 0x2B181A)
    static let destructiveBorder = Color(hex: 0x7D4347)

    static let uiCanvas = UIColor(hex: 0x0E0F10)
    static let uiSurface = UIColor(hex: 0x161819)
    static let uiElevated = UIColor(hex: 0x1E2123)
    static let uiHairline = UIColor(hex: 0x2A2E31)
    static let uiControlBorder = UIColor(hex: 0x666F75)
    static let uiPrimaryText = UIColor(hex: 0xF2F4F3)
    static let uiSecondaryText = UIColor(hex: 0xA1A8A5)
    static let uiAccentSignal = UIColor(hex: 0x52B788)
    static let uiDestructive = UIColor(hex: 0xF08080)
}

extension Color {
    init(hex: UInt32) {
        self.init(
            .sRGB,
            red: Double((hex >> 16) & 0xFF) / 255.0,
            green: Double((hex >> 8) & 0xFF) / 255.0,
            blue: Double(hex & 0xFF) / 255.0,
            opacity: 1.0
        )
    }
}

extension UIColor {
    convenience init(hex: UInt32) {
        self.init(
            red: CGFloat((hex >> 16) & 0xFF) / 255.0,
            green: CGFloat((hex >> 8) & 0xFF) / 255.0,
            blue: CGFloat(hex & 0xFF) / 255.0,
            alpha: 1.0
        )
    }
}
