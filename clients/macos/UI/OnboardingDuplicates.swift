import SwiftUI

struct OnboardingDuplicates: View {
    let page: UICore.Practice.Ledger
    let perform: PracticePerform
    @State private var at = 0.0
    private let row = 26.0

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 8) {
                Image(systemName: "tablecells.fill").foregroundStyle(.green)
                Text(page.title).font(.system(size: 13, weight: .semibold))
                Spacer()
                Button(page.remove.title) { perform(.remove) }
                    .buttonStyle(CompactPracticeButtonStyle()).disabled(!page.remove.enabled)
            }
            .padding(.horizontal, 14)
            .frame(height: 40)
            Divider()
            line(number: "#", cells: page.columns)
                .font(.system(size: 11, weight: .semibold)).foregroundStyle(PracticeInk.faint)
                .frame(height: 24)
                .padding(.trailing, PracticeScroll<EmptyView>.gutter)
            Divider()
            PracticeScroll(height: row * Double(page.rows.count), at: $at) {
                VStack(spacing: 0) { ForEach(page.rows) { entry($0) } }
            }
            Divider()
            HStack {
                Text(page.status).foregroundStyle(page.missing ? .red : PracticeInk.faint)
                Spacer()
                Text(page.total).fontWeight(.semibold).monospacedDigit()
            }
            .font(.system(size: 12))
            .padding(.horizontal, 14)
            .frame(height: 32)
        }
        .modifier(PracticeCard())
    }

    private func entry(_ entry: UICore.Practice.Ledger.Row) -> some View {
        Button { perform(.toggle(row: entry.id)) } label: {
            line(number: entry.number, cells: [entry.date, entry.merchant, entry.reference, entry.amount], selected: entry.selected)
                .font(.system(size: 12)).monospacedDigit()
                .frame(height: row)
                .background(entry.selected ? Color.accentColor.opacity(0.12) : .clear)
                .overlay(alignment: .bottom) { PracticeInk.line.frame(height: 0.5) }
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel([entry.number, entry.date, entry.merchant, entry.reference, entry.amount].joined(separator: ", "))
        .accessibilityValue(entry.value)
    }

    private func line(number: String, cells: [String], selected: Bool? = nil) -> some View {
        HStack(spacing: 8) {
            Image(systemName: selected == true ? "checkmark.square.fill" : "square")
                .foregroundStyle(selected == true ? Color.accentColor : PracticeInk.faint)
                .opacity(selected == nil ? 0 : 1)
            Text(number).frame(width: 22, alignment: .leading).foregroundStyle(PracticeInk.faint)
            Text(cells[0]).frame(width: 60, alignment: .leading)
            Text(cells[1]).frame(maxWidth: .infinity, alignment: .leading)
            Text(cells[2]).frame(width: 100, alignment: .leading)
            Text(cells[3]).frame(width: 80, alignment: .trailing)
        }
        .padding(.horizontal, 14)
    }
}
