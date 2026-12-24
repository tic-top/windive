import CoreGraphics
import SkydiveCore

enum InputGeometry {
    typealias Limits = SkydiveInputLimits
    typealias Growth = SkydiveInputGrowth
    typealias GrowthSample = SkydiveInputGrowthSample

    static func limits(panelWidth: Double, visibleHeight: Double) -> Limits { skydive_input_limits(panelWidth, visibleHeight) }

    static func layout(width: Double, buttons: Double, textHeight: Double, expansion: Double) -> SkydiveInputLayout {
        skydive_input_layout(width, buttons, textHeight, expansion)
    }

    static func springResponse(submitting: Bool) -> Double { skydive_input_spring_response(submitting) }

    static func grow(_ growth: Growth, submitting: Bool, elapsed: Double) -> GrowthSample {
        skydive_input_grow(growth, submitting, elapsed)
    }
}

extension SkydiveInputLimits: @retroactive Equatable {
    public static func == (left: Self, right: Self) -> Bool {
        (left.collapsed_width, left.expanded_width, left.collapsed_text, left.text_height)
            == (right.collapsed_width, right.expanded_width, right.collapsed_text, right.text_height)
    }
}
