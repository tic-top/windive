class TopmostForm : Form
{
    internal const int Topmost = 0x8;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= Topmost;
            return parameters;
        }
    }
}
