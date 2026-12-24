struct InkSettings: Equatable {
    let speed: Double
    let smoothing: Double
    let tools: [String]

    init(_ rows: [UICore.Setting]) {
        func value(_ id: UICore.SettingID) -> Any? { rows.first { $0.id == id }?.value }
        speed = value(.inkSpeed) as? Double ?? 0
        smoothing = value(.inkSmoothing) as? Double ?? 0
        tools = value(.inkTools) as? [String] ?? []
    }
}
