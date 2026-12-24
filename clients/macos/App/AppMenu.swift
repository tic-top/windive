import AppKit
import CoreServices

@MainActor
enum AppMenu {
    struct Item {
        let title: String
        let action: Selector
        var key = ""
        var modifiers: NSEvent.ModifierFlags = .command
        weak var target: AnyObject?
    }

    static func item(_ row: Item) -> NSMenuItem {
        let item = NSMenuItem(title: row.title, action: row.action, keyEquivalent: row.key)
        item.keyEquivalentModifierMask = row.modifiers
        item.target = row.target
        return item
    }

    static func menu(_ title: String = "", _ sections: [[Item]]) -> NSMenu {
        let menu = NSMenu(title: title)
        for (index, section) in sections.enumerated() {
            if index > 0 { menu.addItem(.separator()) }
            section.forEach { menu.addItem(item($0)) }
        }
        return menu
    }

    static func main(session: [Item], settings: Item, quit: Item) -> NSMenu {
        let bar = NSMenu()
        for menu in [
            menu(UICore.text("app.name"), [
                [Item(title: UICore.text("menu.about"), action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)))],
                session,
                [settings],
                [Item(title: UICore.text("menu.hide"), action: #selector(NSApplication.hide(_:)), key: "h"),
                 Item(title: UICore.text("menu.hideOthers"), action: #selector(NSApplication.hideOtherApplications(_:)), key: "h",
                      modifiers: [.command, .option]),
                 Item(title: UICore.text("menu.showAll"), action: #selector(NSApplication.unhideAllApplications(_:)))],
                [quit]
            ]),
            menu(UICore.text("menu.edit"), [
                [Item(title: UICore.text("menu.undo"), action: Selector(("undo:")), key: "z"),
                 Item(title: UICore.text("menu.redo"), action: Selector(("redo:")), key: "z", modifiers: [.command, .shift])],
                [Item(title: UICore.text("menu.cut"), action: #selector(NSText.cut(_:)), key: "x"),
                 Item(title: UICore.text("menu.copy"), action: #selector(NSText.copy(_:)), key: "c"),
                 Item(title: UICore.text("menu.paste"), action: #selector(NSText.paste(_:)), key: "v"),
                 Item(title: UICore.text("menu.selectAll"), action: #selector(NSText.selectAll(_:)), key: "a")]
            ]),
            menu(UICore.text("menu.window"), [
                [Item(title: UICore.text("menu.minimize"), action: #selector(NSWindow.performMiniaturize(_:)), key: "m"),
                 Item(title: UICore.text("menu.close"), action: #selector(NSWindow.performClose(_:)), key: "w")]
            ])
        ] {
            let item = NSMenuItem(title: menu.title, action: nil, keyEquivalent: "")
            item.submenu = menu
            bar.addItem(item)
        }
        return bar
    }

    static func sender(of event: NSAppleEventDescriptor?) -> Int32? {
        event?.attributeDescriptor(forKeyword: AEKeyword(keySenderPIDAttr))?.int32Value
    }

    static func opensFromDock(_ sender: Int32?, named name: (Int32) -> String? = {
        NSRunningApplication(processIdentifier: $0)?.bundleIdentifier
    }) -> Bool {
        sender.flatMap(name) == "com.apple.dock"
    }
}
