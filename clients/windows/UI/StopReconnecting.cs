using System.Windows.Forms;

sealed partial class Realtime
{
    sealed class StopReconnecting
    {
        readonly Button stop;
        readonly Spinner spinner = new() { Visible = false };
        bool active, hovered;

        internal StopReconnecting(Button stop)
        {
            this.stop = stop;
            stop.Controls.Add(spinner);
            spinner.MouseEnter += (_, _) => Hover(true);
            stop.MouseEnter += (_, _) => Hover(true);
            stop.MouseLeave += (_, _) => Hover(stop.ClientRectangle.Contains(stop.PointToClient(Control.MousePosition)));
        }

        internal bool Spins => active && !hovered;

        internal void Update(bool reconnecting)
        {
            active = reconnecting;
            Show();
        }

        internal void Hover(bool over)
        {
            hovered = over;
            Show();
        }

        void Show()
        {
            spinner.BackColor = stop.BackColor;
            spinner.Bounds = stop.ClientRectangle;
            spinner.Visible = Spins;
        }
    }
}
