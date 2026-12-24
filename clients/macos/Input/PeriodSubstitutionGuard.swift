import AppKit
import Darwin

final class PeriodSubstitutionGuard: @unchecked Sendable {
    struct Preference {
        let read: () -> Bool?
        let store: (Bool?) -> Bool

        func write(_ value: Bool?) -> Bool { store(value) && read() == value }

        static func stored(_ key: String, in domain: String) -> Self {
            let key = key as CFString, domain = domain as CFString
            let user = kCFPreferencesCurrentUser, host = kCFPreferencesAnyHost
            return Self(read: { CFPreferencesCopyValue(key, domain, user, host) as? Bool }, store: { value in
                CFPreferencesSetValue(key, value.map { $0 as CFBoolean }, domain, user, host)
                return CFPreferencesSynchronize(domain, user, host)
            })
        }
    }

    private static let domain = "local.openskydive.desktop"
    private let period: Preference
    private let record: Preference
    private let systemEnabled: () -> Bool
    private let lock: URL
    private let queue = DispatchQueue(label: "OpenSkydive.PeriodSubstitutionGuard", qos: .userInitiated)
    private var active = false
    private var ownership: FileHandle?

    init(period: Preference, record: Preference, lock: URL, systemEnabled: @escaping () -> Bool) {
        self.period = period
        self.record = record
        self.lock = lock
        self.systemEnabled = systemEnabled
        queue.async { [self] in
            guard let owner = takeOwnership() else { return }
            _ = recover()
            close(owner)
        }
    }

    static func live() -> PeriodSubstitutionGuard {
        PeriodSubstitutionGuard(period: .stored("NSAutomaticPeriodSubstitutionEnabled", in: kCFPreferencesAnyApplication as String),
                                record: .stored("OpenSkydivePeriodSubstitutionRestore", in: domain),
                                lock: .applicationSupportDirectory.appending(path: domain + ".period.lock"),
                                systemEnabled: { NSSpellChecker.isAutomaticPeriodSubstitutionEnabled })
    }

    func setActive(_ value: Bool) {
        queue.async { [self] in
            guard value != active else { return }
            active = value
            if value { suppress() } else { restore() }
        }
    }

    func finish() {
        setActive(false)
        waitUntilSettled()
    }

    func waitUntilSettled() { queue.sync {} }

    private func suppress() {
        guard let owner = takeOwnership() else { return }
        let current = recover() ? period.read() : false
        guard current ?? systemEnabled(), record.write(current != nil) else { return close(owner) }
        guard period.write(false) else {
            _ = recover()
            return close(owner)
        }
        ownership = owner
    }

    private func restore() {
        guard let owner = ownership else { return }
        ownership = nil
        _ = recover()
        close(owner)
    }

    private func recover() -> Bool {
        guard let explicit = record.read() else { return true }
        if period.read() == false, !period.write(explicit ? true : nil) { return false }
        return record.write(nil)
    }

    private func takeOwnership() -> FileHandle? {
        let descriptor = open(lock.path, O_RDWR | O_EXLOCK | O_NONBLOCK | O_CREAT | O_NOFOLLOW | O_CLOEXEC, 0o600)
        return descriptor < 0 ? nil : FileHandle(fileDescriptor: descriptor, closeOnDealloc: true)
    }

    private func close(_ owner: FileHandle) { try? owner.close() }
}
