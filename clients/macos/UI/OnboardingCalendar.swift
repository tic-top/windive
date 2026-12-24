import SwiftUI

struct OnboardingCalendar: View {
    let page: UICore.Practice.Calendar
    let perform: PracticePerform
    @State private var at = 0.0
    private let gutter: CGFloat = 52
    private let top = 8.0
    private let colors: [Color] = [.blue, .purple, .orange]

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 8) {
                Image(systemName: "calendar").foregroundStyle(.red)
                Text(page.title).fontWeight(.semibold)
                Spacer()
                turn("chevron.left", label: "setup.practice.calendar.previous", second: false)
                Text(page.date).fontWeight(.medium).frame(width: 90)
                turn("chevron.right", label: "setup.practice.calendar.next", second: true)
            }
            .font(.system(size: 13))
            .padding(.horizontal, 14)
            .frame(height: 38)
            Divider()
            HStack(spacing: 0) {
                Color.clear.frame(width: gutter)
                ForEach(page.owners, id: \.self) { Text($0).frame(maxWidth: .infinity) }
                Color.clear.frame(width: PracticeScroll<EmptyView>.gutter)
            }
            .font(.system(size: 11, weight: .medium)).foregroundStyle(PracticeInk.faint)
            .frame(height: 24)
            Divider()
            PracticeScroll(height: page.minutes + 2 * top, at: $at) { grid }
            Divider()
            HStack {
                Text(page.status).font(.system(size: 13)).foregroundStyle(page.conflict ? .red : PracticeInk.faint)
                Spacer()
                Button(page.schedule.title) { perform(.schedule) }
                    .buttonStyle(PracticeActionStyle()).disabled(!page.schedule.enabled)
            }
            .padding(.horizontal, 14)
            .frame(height: 50)
        }
        .modifier(PracticeCard())
        .onChange(of: page.second) { at = 0 }
    }

    private func turn(_ symbol: String, label: String, second: Bool) -> some View {
        Button { perform(.day(second: second)) } label: { Image(systemName: symbol).frame(width: 24, height: 24).contentShape(Rectangle()) }
            .buttonStyle(.plain)
            .accessibilityLabel(UICore.text(label))
            .disabled(!page.canMove || page.second == second)
    }

    private var grid: some View {
        HStack(spacing: 0) {
            ZStack(alignment: .topTrailing) {
                Color.clear
                ForEach(page.hours, id: \.at) { hour in
                    Text(hour.label).font(.system(size: 10)).foregroundStyle(PracticeInk.faint)
                        .frame(height: 12).padding(.trailing, 6).offset(y: hour.at - 6)
                }
            }
            .frame(width: gutter)
            GeometryReader { proxy in columns(width: proxy.size.width) }
        }
        .frame(height: page.minutes)
        .padding(.vertical, top)
    }

    private func columns(width: CGFloat) -> some View {
        let column = width / CGFloat(page.owners.count)
        return ZStack(alignment: .topLeading) {
            ForEach(page.hours, id: \.at) { PracticeInk.line.frame(width: width, height: 1).offset(y: $0.at) }
            ForEach(page.owners.indices, id: \.self) { PracticeInk.line.frame(width: 1, height: page.minutes).offset(x: CGFloat($0) * column) }
            ForEach(page.events, id: \.label) { event in
                let color = colors[event.owner % colors.count]
                Text(event.name)
                    .font(.system(size: 11, weight: .medium)).lineLimit(1)
                    .padding(.horizontal, 6).padding(.top, 3)
                    .frame(width: column - 5, height: event.end - event.start - 2, alignment: .topLeading)
                    .background(color.opacity(0.18), in: RoundedRectangle(cornerRadius: 5))
                    .offset(x: CGFloat(event.owner) * column + 3, y: event.start + 1)
                    .accessibilityLabel(event.label)
            }
            if let start = page.start {
                let color: Color = page.conflict ? .red : .green
                Text(page.title)
                    .font(.system(size: 11, weight: .semibold))
                    .padding(.horizontal, 6)
                    .frame(width: width - 4, height: page.length - 2, alignment: .leading)
                    .background(color.opacity(0.28), in: RoundedRectangle(cornerRadius: 5))
                    .overlay(RoundedRectangle(cornerRadius: 5).stroke(color, lineWidth: 1.5))
                    .offset(x: 3, y: start + 1)
                    .accessibilityHidden(true)
            }
        }
        .frame(width: width, height: page.minutes, alignment: .topLeading)
        .contentShape(Rectangle())
        .onTapGesture(coordinateSpace: .local) { perform(.select(y: $0.y)) }
        .accessibilityElement(children: .contain)
        .accessibilityLabel(UICore.text("setup.practice.calendar.start"))
        .accessibilityValue(page.status)
        .accessibilityAdjustableAction { perform(.move(later: $0 == .increment)) }
    }
}
