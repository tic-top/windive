import CoreGraphics
import Foundation

struct PointerDeliveryState {
    private var observed: [UInt32: CGEventTimestamp] = [:]
    private var expected: (type: UInt32, after: CGEventTimestamp)?
    private(set) var interrupted = false

    var delivered: Bool {
        guard let expected else { return true }
        return observed[expected.type].map { $0 >= expected.after } ?? false
    }

    mutating func expect(_ event: CGEvent) {
        expected = (event.type.rawValue, event.timestamp)
    }

    mutating func observe(_ event: CGEvent) {
        guard event.getIntegerValueField(.eventSourceUserData) == RealtimeInput.marker else { return }
        observed[event.type.rawValue] = max(observed[event.type.rawValue, default: 0], event.timestamp)
    }

    mutating func interrupt() {
        interrupted = true
    }
}

@MainActor
final class PointerDelivery {
    typealias Observe = (_ delivery: PointerDelivery) -> (() -> Void)?

    static let types: [CGEventType] = [.mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged,
                                       .leftMouseDown, .leftMouseUp, .rightMouseDown, .rightMouseUp,
                                       .otherMouseDown, .otherMouseUp, .scrollWheel]

    var limit: Duration = .seconds(1)
    var observer: Observe = PointerDelivery.tap
    private var state = PointerDeliveryState()
    private var stopObserving: (() -> Void)?
    private var generation: UInt64 = 0

    func start() throws {
        guard stopObserving == nil else { return }
        guard let stop = observer(self) else {
            throw OpenSkydiveError.message(UICore.text("notice.deliveryUnobservable"))
        }
        stopObserving = stop
    }

    func stop() {
        generation &+= 1
        stopObserving?()
        stopObserving = nil
        state = PointerDeliveryState()
    }

    func expect(_ event: CGEvent) {
        guard stopObserving != nil, Self.types.contains(event.type) else { return }
        state.expect(event)
    }

    func observe(_ type: CGEventType, _ event: CGEvent) {
        switch type {
        case .tapDisabledByTimeout, .tapDisabledByUserInput: state.interrupt()
        default: state.observe(event)
        }
    }

    func wait(_ waiting: () -> Void) async throws {
        guard stopObserving != nil else { return }
        let started = generation, deadline = ContinuousClock.now.advanced(by: limit)
        while true {
            waiting()
            guard generation == started, !state.interrupted else {
                throw OpenSkydiveError.message(UICore.text("notice.deliveryInterrupted"))
            }
            if state.delivered { return }
            guard ContinuousClock.now < deadline else {
                throw OpenSkydiveError.message(UICore.text("notice.deliveryTimedOut"))
            }
            try await Task.sleep(for: .milliseconds(2))
        }
    }

    static func tap(_ delivery: PointerDelivery) -> (() -> Void)? {
        let mask = types.reduce(CGEventMask(0)) { $0 | 1 << CGEventMask($1.rawValue) }
        let callback: CGEventTapCallBack = { _, type, event, info in
            if let info {
                MainActor.assumeIsolated {
                    Unmanaged<PointerDelivery>.fromOpaque(info).takeUnretainedValue().observe(type, event)
                }
            }
            return Unmanaged.passUnretained(event)
        }
        guard let port = CGEvent.tapCreate(tap: .cgAnnotatedSessionEventTap, place: .tailAppendEventTap, options: .listenOnly,
                                           eventsOfInterest: mask, callback: callback,
                                           userInfo: Unmanaged.passUnretained(delivery).toOpaque()),
              let source = CFMachPortCreateRunLoopSource(nil, port, 0) else { return nil }
        CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
        CGEvent.tapEnable(tap: port, enable: true)
        return {
            CGEvent.tapEnable(tap: port, enable: false)
            CFRunLoopRemoveSource(CFRunLoopGetMain(), source, .commonModes)
            CFMachPortInvalidate(port)
            withExtendedLifetime(delivery) {}
        }
    }
}
