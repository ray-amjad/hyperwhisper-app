//
//  InlineErrorToast.swift
//  hyperwhisper
//
//  INLINE ERROR TOAST
//  A compact, auto-dismissing error pill that appears above the recording dialog.
//  Shows error message with countdown timer and optional action button.
//
//  DESIGN SPECIFICATIONS:
//  - Shape: Rounded pill (same as RecordingDialog - cornerRadius: height/2)
//  - Size: 420x64pt (wider than recording dialog's 200x40)
//  - Background: Same as recording dialog (Color.black.opacity(0.85))
//  - Border: Same subtle white border (Color.white.opacity(0.1))
//
//  LAYOUT: [⚠️ Error icon] [Error message...] [8] [Open Settings]
//  - Warning icon (yellow/orange)
//  - Error message, up to three lines (issue #1563), truncated past that
//  - Countdown number (8→7→6→5→4→3→2→1)
//  - Settings or Model Library button for actionable errors
//
//  BEHAVIOR:
//  1. Appears with slide-down + fade animation
//  2. Countdown from 8 seconds
//  3. Dismisses with slide-up + fade animation
//  4. Recording dialog stays open (does NOT close)
//

import SwiftUI

// MARK: - Inline Error Toast View

/// A compact error pill view that displays above the recording dialog
///
/// **What This Does:**
/// - Shows error message in a small, non-intrusive pill
/// - Auto-dismisses after countdown (default 8 seconds)
/// - Offers Settings or Model Library for actionable errors
///
/// **Design Philosophy:**
/// Unlike the large modal ErrorToastManager (400x220px), this is designed to be
/// unobtrusive and temporary. The user sees the error but can continue working
/// immediately without clicking any buttons.
struct InlineErrorToast: View {
    // MARK: - Properties

    /// The error message to display (wraps to three lines, truncated past that)
    let message: String

    enum Action: Equatable {
        case settings
        case modelLibrary(String?)

        var title: String {
            switch self {
            case .settings: return "common.open.settings".localized
            case .modelLibrary: return "transcription.error.openModelLibrary".localized
            }
        }

        static func forError(_ error: TranscriptionError, modelID: String? = nil) -> Self? {
            if case .modelNotDownloaded = error {
                return .modelLibrary(modelID ?? error.missingModelName)
            }
            return error.showSettingsButton ? .settings : nil
        }
    }

    let action: Action?
    let onDismiss: () -> Void
    let onAction: (Action) -> Void

    // MARK: - State

    /// Countdown seconds remaining (starts at 8)
    /// 8 seconds gives users enough time to read the error message
    @State private var countdown: Int = 8

    /// Timer for countdown
    @State private var timer: Timer?

    /// Animation state for appearing/disappearing
    @State private var isVisible: Bool = false

    // MARK: - Size Configuration

    /// Shared with the panel. Leave room for three lines beside a translated
    /// Open Settings button, including scripts with taller line metrics.
    static let toastWidth: CGFloat = 420
    static let toastHeight: CGFloat = 64

    static let horizontalPadding: CGFloat = 12
    static let verticalPadding: CGFloat = 4
    static let itemSpacing: CGFloat = 8
    static let countdownWidth: CGFloat = 14

    /// Keep the end of the raw-transcript message visible in every locale.
    static let messageLineLimit = 3
    static let messageFont: Font = .system(size: 11, weight: .medium)

    // MARK: - Body

    var body: some View {
        HStack(spacing: Self.itemSpacing) {
            // Warning icon (yellow/orange)
            Self.warningIcon

            // Error message (centered, up to three lines)
            Text(message)
                .font(Self.messageFont)
                .foregroundColor(.white.opacity(0.9))
                .multilineTextAlignment(.center)
                .lineLimit(Self.messageLineLimit)
                .truncationMode(.tail)
                .frame(maxWidth: .infinity)

            // Countdown number
            Text("\(countdown)")
                .font(.system(size: 10, weight: .semibold, design: .monospaced))
                .foregroundColor(.white.opacity(0.6))
                .frame(width: Self.countdownWidth)

            if let action {
                Button {
                    stopTimer()
                    onAction(action)
                } label: {
                    Self.settingsButtonLabel(action.title)
                        .fixedSize()
                }
                .buttonStyle(.plain)
            }
        }
        .padding(.horizontal, Self.horizontalPadding)
        .padding(.vertical, Self.verticalPadding)
        .frame(width: Self.toastWidth, height: Self.toastHeight)
        .background(
            // BACKGROUND: Same style as RecordingDialog
            RoundedRectangle(cornerRadius: Self.toastHeight / 2)
                .fill(Color.black.opacity(0.85))
        )
        .overlay(
            // BORDER: Same subtle white border as RecordingDialog
            RoundedRectangle(cornerRadius: Self.toastHeight / 2)
                .stroke(Color.white.opacity(0.1), lineWidth: 1)
        )
        .shadow(color: .black.opacity(0.3), radius: 10, y: 4)
        // ANIMATION: Slide down from above + fade in
        .offset(y: isVisible ? 0 : -20)
        .opacity(isVisible ? 1.0 : 0.0)
        .onAppear {
            // Start appear animation
            withAnimation(.spring(response: 0.3, dampingFraction: 0.7)) {
                isVisible = true
            }
            // Start countdown timer
            startTimer()
        }
        .onDisappear {
            stopTimer()
        }
    }

    // MARK: - Fixed-Width Parts

    /// The row's fixed-width parts, shared with `InlineErrorToastLayoutTests`
    /// so it measures the width the message is really left with.
    static var warningIcon: some View {
        Image(systemName: "exclamationmark.triangle.fill")
            .font(.system(size: 12, weight: .semibold))
            .foregroundColor(.orange)
    }

    /// `title` is a parameter only so the layout test can measure each translated
    /// label whatever language the test machine runs in.
    static func settingsButtonLabel(_ title: String = "common.open.settings".localized) -> some View {
        Text(title)
            .font(.system(size: 9, weight: .semibold))
            .foregroundColor(.white)
            .padding(.horizontal, 8)
            .padding(.vertical, 4)
            .background(
                Capsule()
                    .fill(Color.white.opacity(0.15))
            )
    }

    // MARK: - Timer Methods

    /// Start the countdown timer
    private func startTimer() {
        timer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { _ in
            if countdown > 1 {
                countdown -= 1
            } else {
                // Countdown complete - dismiss with animation
                dismissWithAnimation()
            }
        }
    }

    /// Stop the countdown timer
    private func stopTimer() {
        timer?.invalidate()
        timer = nil
    }

    /// Dismiss the toast with slide-up + fade animation
    private func dismissWithAnimation() {
        stopTimer()
        // ANIMATION: Slide up + fade out
        withAnimation(.easeOut(duration: 0.2)) {
            isVisible = false
        }
        // Call dismiss after animation completes
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.2) {
            onDismiss()
        }
    }
}

// MARK: - Preview

#Preview {
    VStack(spacing: 20) {
        // Preview: No Settings button (no speech detected)
        InlineErrorToast(
            message: "No speech detected",
            action: nil,
            onDismiss: {},
            onAction: { _ in }
        )

        // Preview: With Settings button (API key error)
        InlineErrorToast(
            message: "API key is required for OpenAI",
            action: .settings,
            onDismiss: {},
            onAction: { _ in }
        )

        // Preview: Two-line message (issue #1563)
        InlineErrorToast(
            message: "OpenAI rejected your API key — your raw transcript was kept.",
            action: .settings,
            onDismiss: {},
            onAction: { _ in }
        )

        // Preview: Long message
        InlineErrorToast(
            message: "This is a very long error message that should be truncated if it needs more than three lines",
            action: .settings,
            onDismiss: {},
            onAction: { _ in }
        )
    }
    .padding()
    .background(Color.gray.opacity(0.3))
}
