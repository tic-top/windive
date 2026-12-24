import SwiftUI

struct OnboardingExpenseForm: View {
    let page: UICore.Practice.Expense
    let perform: PracticePerform
    @State private var at = 0.0
    @State private var visible = 0.0
    @State private var fold: ReceiptFold
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @FocusState private var focused: String?
    private let row = 62.0
    private let section = 26.0

    init(page: UICore.Practice.Expense, perform: @escaping PracticePerform) {
        self.page = page
        self.perform = perform
        _fold = State(initialValue: ReceiptFold(items: max(0, page.fields.count / 3 - 2)))
    }

    private var rows: [[UICore.Practice.Expense.Field]] {
        stride(from: 0, to: page.fields.count, by: 3).map { Array(page.fields[$0..<min($0 + 3, page.fields.count)]) }
    }

    private func top(_ index: Int) -> Double {
        Double(index) * row + section * (index == 0 ? 1 : index < rows.count - 1 ? 2 : 3)
    }

    private var height: Double { top(rows.count - 1) + row + 8 }
    private var layout: SceneMotion.Receipt { SceneMotion.receiptLayout(content: height, offset: at, visible: visible) }

    var body: some View {
        HStack(alignment: .top, spacing: 12) {
            receipt.frame(width: 190)
            form
        }
    }

    private var form: some View {
        VStack(spacing: 0) {
            HStack {
                Text(page.heading).font(.system(size: 14, weight: .semibold))
                Spacer()
                Text(page.required).font(.system(size: 11)).foregroundStyle(PracticeInk.faint)
            }
            .padding(.horizontal, 14).frame(height: 38)
            Divider()
            GeometryReader { proxy in
                PracticeScroll(height: height, at: $at) { fields }
                    .overlay(alignment: .leading) {
                        if visible > 0 {
                            ReceiptPaper(length: height, folded: fold.folded, remaining: layout.remaining)
                                .padding(.trailing, 12)
                        }
                    }
                    .clipped()
                    .onAppear {
                        visible = proxy.size.height
                        fold.scroll(layout, reduceMotion: reduceMotion)
                    }
                    .onChange(of: at) { fold.scroll(layout, reduceMotion: reduceMotion) }
            }
            Divider()
            HStack(spacing: 10) {
                VStack(alignment: .leading, spacing: 5) {
                    Text(page.progress).font(.system(size: 11)).foregroundStyle(PracticeInk.faint)
                    GeometryReader { proxy in
                        Capsule().fill(PracticeInk.line)
                        Capsule().fill(.blue).frame(width: proxy.size.width * Double(page.filled) / Double(page.count))
                    }
                    .frame(height: 4)
                    .accessibilityHidden(true)
                }
                Button(page.submit.title) { perform(.submit) }
                    .buttonStyle(PracticeActionStyle()).disabled(!page.submit.enabled)
            }
            .padding(.horizontal, 14).frame(height: 50)
        }
        .modifier(PracticeCard())
        .onChange(of: focused) { old, new in
            if let old { perform(.leave(field: old)) }
            if let new { at = offset(showing: new, wrong: false, container: visible, at: at) }
        }
        .onChange(of: page.invalid) { _, invalid in
            guard let invalid else { return }
            focused = invalid
            at = offset(showing: invalid, wrong: true, container: visible, at: at)
        }
        .onChange(of: page.submitted) { _, submitted in if submitted { focused = nil } }
    }

    func offset(showing field: String, wrong: Bool, container: Double, at: Double) -> Double {
        guard container > 0, let index = page.fields.firstIndex(where: { $0.id == field }) else { return at }
        let start = top(index / 3)
        return UICore.scroll(container: container, content: height, inset: OnboardingScrollbar.inset, at: at,
                             .show(top: start, bottom: start + row, anchor: wrong ? 0.5 : page.fields[index].anchor))?.at ?? at
    }

    private var fields: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Array(rows.enumerated()), id: \.offset) { index, fields in
                if index == 0 || index == 1 || index == rows.count - 1 {
                    Text(index == 0 ? page.dateHeading : index == rows.count - 1 ? page.paymentHeading : page.itemsHeading)
                        .font(.system(size: 12, weight: .semibold)).frame(height: section, alignment: .bottom)
                }
                HStack(alignment: .top, spacing: 8) { ForEach(fields) { entry($0) } }.frame(height: row, alignment: .top)
            }
        }
        .padding(.horizontal, 14)
    }

    private func entry(_ field: UICore.Practice.Expense.Field) -> some View {
        let border: Color = field.error != nil ? .red : focused == field.id ? .accentColor : Color(white: 0.75)
        return VStack(alignment: .leading, spacing: 2) {
            Text(field.label).font(.system(size: 10)).foregroundStyle(PracticeInk.faint).lineLimit(1).minimumScaleFactor(0.7).frame(height: 13)
            TextField(field.placeholder, text: Binding(get: { field.text }, set: { perform(.edit(field: field.id, text: $0)) }))
                .textFieldStyle(.plain).font(.system(size: 12)).focused($focused, equals: field.id)
                .padding(.horizontal, 7).frame(height: 26)
                .background(PracticeInk.paper, in: RoundedRectangle(cornerRadius: 5))
                .overlay(RoundedRectangle(cornerRadius: 5).stroke(border, lineWidth: 1))
                .disabled(page.submitted)
                .accessibilityLabel(field.label)
                .accessibilityHint(field.error ?? "")
            if let error = field.error {
                Text(error).font(.system(size: 12)).foregroundStyle(.red).lineLimit(1).minimumScaleFactor(0.6)
            }
        }
    }

    private var receipt: some View {
        VStack(alignment: .leading, spacing: 3) {
            VStack(spacing: 2) {
                Text(page.receipt.merchant).fontWeight(.bold)
                Text(page.receipt.place)
                Text(page.receipt.date)
            }
            .frame(maxWidth: .infinity)
            Divider().padding(.vertical, 5)
            ForEach(page.receipt.lines, id: \.name) { line in
                HStack(spacing: 4) {
                    Text(line.quantity).frame(width: 12, alignment: .leading)
                    Text(line.name).lineLimit(1).minimumScaleFactor(0.7)
                    Spacer(minLength: 2)
                    Text(line.amount)
                }
            }
            Divider().padding(.vertical, 5)
            ForEach(page.receipt.totals) { total in
                HStack {
                    Text(total.label)
                    Spacer()
                    Text(total.amount)
                }
                .fontWeight(total.id == "total" ? .bold : .regular)
            }
        }
        .font(.system(size: 10, design: .monospaced))
        .padding(12)
        .modifier(PracticeCard())
        .accessibilityElement(children: .combine)
        .accessibilityLabel(page.receipt.label)
    }
}
