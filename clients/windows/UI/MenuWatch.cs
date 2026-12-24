using System.Windows.Forms;

static class MenuWatch
{
    internal static ContextMenuStrip Follow(ContextMenuStrip menu, Action<bool> changed)
    {
        menu.Opened += (_, _) => changed(true);
        menu.Closed += (_, _) => changed(false);
        return menu;
    }

    internal static ComboBox Follow(ComboBox choice, Action<bool> changed)
    {
        bool open = false;
        void Set(bool value)
        {
            if (open == value) return;
            open = value;
            changed(value);
        }
        choice.DropDown += (_, _) => Set(true);
        choice.DropDownClosed += (_, _) => Set(false);
        choice.Disposed += (_, _) => Set(false);
        return choice;
    }
}
