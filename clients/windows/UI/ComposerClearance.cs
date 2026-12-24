static class ComposerClearance
{
    internal static ApplicationCore.PointerClearance For(string type, bool dragging, bool expanded, bool other, bool focused, bool over)
    {
        var contact = dragging || type == "drag" ? ApplicationCore.PointerContact.Held
            : type == "move" ? ApplicationCore.PointerContact.Hover : ApplicationCore.PointerContact.Press;
        return ApplicationCore.Clearance(contact, expanded || other, expanded && focused, over);
    }
}
