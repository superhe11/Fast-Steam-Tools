using Fst.Core;

namespace Fst.App;

internal sealed class CartForm : FstWindow
{
    public CartForm(JobService jobs, RyuuSession session, Action connect) : base("FST", new Size(660, 540))
    {
        var selection = new CartSelection(jobs.Cart);
        var list = new Panel { Bounds = new Rectangle(20, 118, 620, 294), BackColor = UiTheme.Surface, AutoScroll = true };
        var status = UiTheme.Label("", new Rectangle(20, 424, 620, 44), 10, muted: true);
        var all = UiTheme.Button("Select all", new Rectangle(232, 66, 197, 38));
        var failed = UiTheme.Button("Select failed", new Rectangle(443, 66, 197, 38));
        var remove = UiTheme.Button("Remove from cart", new Rectangle(20, 478, 303, 40));
        var install = UiTheme.Button("", new Rectangle(337, 478, 303, 40), true);
        Controls.AddRange([UiTheme.Label("Cart", new Rectangle(20, 73, 200, 30), 15, bold: true), all, failed, list, status, remove, install]);
        string? error = null;
        var selecting = false;
        void UpdateButtons()
        {
            var count = selection.SelectedCount;
            all.Enabled = selection.Entries.Length > 0;
            failed.Enabled = selection.Entries.Any(e => e.Failed);
            install.Enabled = remove.Enabled = count > 0 && !jobs.IsBusy;
            UiTheme.SetText(install, session.Connected ? L.F("Install ({0})", count) : "Connect Ryuu");
            UiTheme.SetText(status, error ?? jobs.Cart.LoadError ?? (selection.Entries.Length == 0
                ? "Add games from the Steam store to your FST cart."
                : "Steam will be closed before adding a game."));
        }
        void Reload()
        {
            if (selection.Refresh())
            {
                list.SuspendLayout();
                while (list.Controls.Count > 0)
                    list.Controls[0].Dispose();
                foreach (var entry in selection.Entries)
                {
                    var box = new FstCheckBox
                    {
                        Tag = entry,
                        Text = entry.Label(),
                        Checked = selection.IsSelected(entry.AppId),
                        Bounds = new Rectangle(14, 8 + list.Controls.Count * 38, 565, 34)
                    };
                    box.CheckedChanged += (_, _) =>
                    {
                        if (selecting)
                            return;
                        selection.Set(entry.AppId, box.Checked);
                        UpdateButtons();
                    };
                    list.Controls.Add(box);
                }
                list.ResumeLayout();
            }
            UpdateButtons();
        }
        void SelectEntries(bool failedOnly)
        {
            selection.Select(failedOnly);
            selecting = true;
            foreach (FstCheckBox box in list.Controls)
                box.Checked = selection.IsSelected(((CartEntry)box.Tag!).AppId);
            selecting = false;
            UpdateButtons();
        }
        all.Click += (_, _) => SelectEntries(false);
        failed.Click += (_, _) => SelectEntries(true);
        remove.Click += (_, _) =>
        {
            try
            {
                error = null;
                jobs.Cart.Remove(selection.Selected);
            }
            catch (Exception e) { error = L.T(e.Message); }
            Reload();
        };
        install.Click += (_, _) =>
        {
            if (!session.Connected)
            {
                connect();
                return;
            }
            try
            {
                jobs.InstallSelected(selection.Selected);
                Close();
            }
            catch (Exception e) { error = L.T(e.Message); Reload(); }
        };
        var timer = new System.Windows.Forms.Timer { Interval = 1500 };
        timer.Tick += (_, _) => Reload();
        Disposed += (_, _) => timer.Dispose();
        Reload();
        timer.Start();
    }
}
