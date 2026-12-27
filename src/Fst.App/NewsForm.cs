using System.Diagnostics;
using System.Text.Json;
using Fst.Core;

namespace Fst.App;

internal sealed class NewsForm : FstWindow
{
    private readonly AppNewsService news;
    private readonly Action? update;
    private readonly CancellationToken stopping;
    private readonly FlowLayoutPanel cards;
    private readonly Label status;
    private readonly FstButton check, read;
    private bool checking;
    private string? viewKey;

    public NewsForm(AppNewsService news, CancellationToken stopping, Action? update = null) : base("Fast Steam Tools", new Size(660, 620))
    {
        this.news = news;
        this.update = update;
        this.stopping = stopping;
        Controls.Add(UiTheme.Label("News and updates", new Rectangle(20, 64, 620, 32), 18, bold: true));
        cards = new FlowLayoutPanel { Bounds = new Rectangle(20, 112, 620, 376), AutoScroll = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = UiTheme.Background };
        Controls.Add(cards);
        status = UiTheme.Label("Checking for news…", new Rectangle(20, 494, 620, 64), 9, muted: true);
        Controls.Add(status);
        check = UiTheme.Button("Check now", new Rectangle(20, 564, 303, 36));
        check.Click += async (_, _) =>
        {
            checking = true;
            RefreshNews();
            try
            {
                await news.RefreshAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            finally { checking = false; if (!IsDisposed) RefreshNews(); }
        };
        Controls.Add(check);
        read = UiTheme.Button("Mark all as read", new Rectangle(337, 564, 303, 36));
        read.Click += (_, _) => { news.MarkRead(news.Items(L.Language).Select(item => item.Id)); RefreshNews(); };
        Controls.Add(read);
        L.Changed += RefreshNews;
        FormClosed += (_, _) => L.Changed -= RefreshNews;
        RefreshNews();
    }

    public void RefreshNews()
    {
        if (IsDisposed)
            return;
        var items = news.Items(L.Language);
        var key = JsonSerializer.Serialize(new
        {
            Language = L.Language,
            items,
            checking,
            news.LastChecked,
            news.AnnouncementsUnavailable,
            news.ReleasesUnavailable,
            news.CacheUnavailable
        });
        if (viewKey == key)
            return;
        viewKey = key;
        cards.SuspendLayout();
        while (cards.Controls.Count > 0)
            cards.Controls[0].Dispose();
        foreach (var item in items)
        {
            var card = UiTheme.Card(new Rectangle(0, 0, 594, 0));
            card.Margin = new Padding(0, 0, 0, 14);
            var title = UiTheme.Label((item.Unread ? "● " : "") + item.Title, new Rectangle(18, 16, 558, 0), 12, bold: true);
            title.AutoSize = true;
            title.MaximumSize = new Size(558, 0);
            title.ForeColor = item.Severity == "critical" ? Color.FromArgb(255, 139, 139) : item.Severity == "warning" ? Color.FromArgb(237, 197, 118) : UiTheme.Ink;
            card.Controls.Add(title);
            var body = UiTheme.Label(item.IsUpdate && update != null ? "FST will restart after the update." : item.Body, new Rectangle(18, title.Bottom + 12, 558, 0));
            body.AutoSize = true;
            body.MaximumSize = new Size(558, 0);
            card.Controls.Add(body);
            card.Height = body.Bottom + 18;
            if (item.Url is not null)
            {
                if (item.IsUpdate && update != null)
                {
                    var install = UiTheme.Button("Update FST", new Rectangle(18, body.Bottom + 14, 272, 36), true);
                    install.Click += (_, _) => update();
                    card.Controls.Add(install);
                }
                var details = UiTheme.Button("Details", item.IsUpdate && update != null
                    ? new Rectangle(304, body.Bottom + 14, 272, 36) : new Rectangle(18, body.Bottom + 14, 558, 36));
                details.Click += (_, _) =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(item.Url) { UseShellExecute = true });
                    }
                    catch (Exception e) { MessageBox.Show(this, L.T(e.Message), "FST", MessageBoxButtons.OK, MessageBoxIcon.Error); }
                };
                card.Controls.Add(details);
                card.Height = details.Bottom + 18;
            }
            cards.Controls.Add(card);
        }
        if (items.Count == 0)
            cards.Controls.Add(UiTheme.Label("No news or updates right now.", new Rectangle(0, 0, 594, 60)));
        cards.ResumeLayout();
        var lines = new List<string> { news.LastChecked is { } time ? L.F("Last checked: {0}", time.ToLocalTime().ToString("g")) : L.T("Checking for news…") };
        if (news.AnnouncementsUnavailable || news.ReleasesUnavailable)
            lines.Add(L.T("Some sources could not be checked. Previously received messages may be shown until they expire."));
        if (news.CacheUnavailable)
            lines.Add(L.T("Could not save news locally. Read messages may appear again after restarting FST."));
        status.Text = string.Join(" ", lines);
        UiTheme.SetText(check, checking ? "Checking…" : "Check now");
        check.Enabled = !checking;
        read.Enabled = items.Any(item => item.Unread);
    }
}
