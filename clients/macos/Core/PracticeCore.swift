import Foundation

extension UICore {
    struct Practice: Decodable {
        enum Exercise: String, Decodable, CaseIterable {
            case expenseForm, scheduleMeeting, podcastTrim, removeDuplicates
        }

        enum Page {
            case expense(Expense)
            case calendar(Calendar)
            case podcast(Podcast)
            case ledger(Ledger)
        }

        struct Button: Decodable {
            let title: String
            let enabled: Bool
        }

        struct Expense: Decodable {
            struct Field: Decodable, Identifiable {
                let id: String
                let label: String
                let placeholder: String
                let text: String
                let error: String?
                let anchor: Double?
            }
            struct Line: Decodable {
                let quantity: String
                let name: String
                let amount: String
            }
            struct Total: Decodable, Identifiable {
                let id: String
                let label: String
                let amount: String
            }
            struct Receipt: Decodable {
                let label: String
                let merchant: String
                let place: String
                let date: String
                let lines: [Line]
                let totals: [Total]
            }
            let heading: String
            let required: String
            let dateHeading: String
            let itemsHeading: String
            let paymentHeading: String
            let fields: [Field]
            let invalid: String?
            let filled: Int
            let count: Int
            let progress: String
            let submitted: Bool
            let submit: Button
            let receipt: Receipt
        }

        struct Calendar: Decodable {
            struct Event: Decodable {
                let owner: Int
                let name: String
                let start: Double
                let end: Double
                let label: String
            }
            struct Hour: Decodable {
                let at: Double
                let label: String
            }
            let title: String
            let date: String
            let second: Bool
            let canMove: Bool
            let owners: [String]
            let minutes: Double
            let length: Double
            let hours: [Hour]
            let events: [Event]
            let start: Double?
            let conflict: Bool
            let status: String
            let saved: Bool
            let schedule: Button
        }

        struct Podcast: Decodable {
            struct Mark: Decodable {
                let at: Double
                let label: String
            }
            let title: String
            let total: Double
            let start: Double
            let end: Double
            let startValue: String
            let endValue: String
            let marks: [Mark]
            let waveform: String
            let warning: String?
            let saved: Bool
            let save: Button
        }

        struct Ledger: Decodable {
            struct Row: Decodable, Identifiable {
                let id: Int
                let number: String
                let date: String
                let merchant: String
                let reference: String
                let amount: String
                let selected: Bool
                let value: String
            }
            let title: String
            let columns: [String]
            let rows: [Row]
            let missing: Bool
            let status: String
            let total: String
            let remove: Button
        }

        let exercise: Exercise
        let phrase: String
        let suggested: Bool
        let hint: String
        let achieved: Bool
        let achievedLabel: String
        let advance: Duration?
        let page: Page

        private enum Key: String, CodingKey {
            case exercise, phrase, suggested, hint, achieved, achievedLabel, advanceMs, page
        }

        init(from decoder: Decoder) throws {
            let values = try decoder.container(keyedBy: Key.self)
            exercise = try values.decode(Exercise.self, forKey: .exercise)
            phrase = try values.decode(String.self, forKey: .phrase)
            suggested = try values.decode(Bool.self, forKey: .suggested)
            hint = try values.decode(String.self, forKey: .hint)
            achieved = try values.decode(Bool.self, forKey: .achieved)
            achievedLabel = try values.decode(String.self, forKey: .achievedLabel)
            advance = try values.decodeIfPresent(Int.self, forKey: .advanceMs).map { .milliseconds($0) }
            page = switch exercise {
            case .expenseForm: .expense(try values.decode(Expense.self, forKey: .page))
            case .scheduleMeeting: .calendar(try values.decode(Calendar.self, forKey: .page))
            case .podcastTrim: .podcast(try values.decode(Podcast.self, forKey: .page))
            case .removeDuplicates: .ledger(try values.decode(Ledger.self, forKey: .page))
            }
        }

        static func decode(_ value: Any?) -> Practice? {
            guard let value = value as? [String: Any],
                  let data = try? JSONSerialization.data(withJSONObject: value) else { return nil }
            return try? JSONDecoder().decode(Practice.self, from: data)
        }

        static let configured: Any? = {
            let arguments = CommandLine.arguments
            guard let flag = arguments.firstIndex(of: "--onboarding-practice"), arguments.indices.contains(flag + 1) else { return nil }
            return try? JSONSerialization.jsonObject(with: Data(arguments[flag + 1].utf8))
        }()
    }

    enum PracticeAction {
        case edit(field: String, text: String)
        case leave(field: String)
        case submit
        case day(second: Bool)
        case select(y: Double)
        case move(later: Bool)
        case schedule
        case drag(edge: Edge, x: Double, width: Double)
        case nudge(edge: Edge, later: Bool)
        case save
        case toggle(row: Int)
        case remove

        enum Edge: String { case start, end }

        var request: [String: Any] {
            switch self {
            case .edit(let field, let text): ["action": "edit", "field": field, "text": text]
            case .leave(let field): ["action": "leave", "field": field]
            case .submit: ["action": "submit"]
            case .day(let second): ["action": "day", "second": second]
            case .select(let y): ["action": "select", "y": y]
            case .move(let later): ["action": "nudge", "later": later]
            case .schedule: ["action": "schedule"]
            case .drag(let edge, let x, let width): ["action": "drag", "edge": edge.rawValue, "x": x, "width": width]
            case .nudge(let edge, let later): ["action": "nudge", "edge": edge.rawValue, "later": later]
            case .save: ["action": "save"]
            case .toggle(let row): ["action": "toggle", "row": row]
            case .remove: ["action": "remove"]
            }
        }
    }

    struct Scrollbar {
        enum Move {
            case press(y: Double)
            case drag(y: Double, grab: Double)
            case wheel(delta: Double, precise: Bool)
            case show(top: Double, bottom: Double, anchor: Double?)

            var request: [String: Any] {
                switch self {
                case .press(let y): ["move": "press", "y": y]
                case .drag(let y, let grab): ["move": "drag", "y": y, "grab": grab]
                case .wheel(let delta, let precise): ["move": "wheel", "delta": delta, "precise": precise]
                case .show(let top, let bottom, let anchor): ["move": "show", "top": top, "bottom": bottom, "anchor": anchor.map { $0 as Any } ?? NSNull()]
                }
            }
        }

        let visible: Bool
        let at: Double
        let thumb: Double
        let offset: Double
        let percent: Double
        let grab: Double?
    }

    static func scroll(container: Double, content: Double, inset: Double, at: Double, _ move: Scrollbar.Move? = nil) -> Scrollbar? {
        let request = ["op": "scroll", "container": container, "content": content, "inset": inset, "at": at]
            .merging(move?.request ?? [:]) { _, new in new }
        guard let bar = call(nil, request)["ok"] as? [String: Any], let visible = bar["visible"] as? Bool,
              let at = bar["at"] as? Double, let thumb = bar["thumb"] as? Double, let offset = bar["offset"] as? Double,
              let percent = bar["percent"] as? Double else { return nil }
        return Scrollbar(visible: visible, at: at, thumb: thumb, offset: offset, percent: percent, grab: bar["grab"] as? Double)
    }

    static let recording: (wav: Data, bars: [Double])? = {
        guard let reply = call(nil, ["op": "recording"])["ok"] as? [String: Any], let text = reply["wav"] as? String,
              let wav = Data(base64Encoded: text), let bars = reply["bars"] as? [Double] else { return nil }
        return (wav, bars)
    }()
}
