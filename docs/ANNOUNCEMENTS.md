# News and application updates

FST checks public GitHub sources at startup and every 15 minutes while running. **News and updates** is available in the main window and tray menu on Windows and Linux. New unread messages trigger one notification per app session and an unread indicator. The news window has a manual check and **Mark all as read**. Reading does not remove a message.

The home screen always shows active **critical** announcements in a red banner and a newer FST release in a separate update banner with a **Download** link. These stay visible after marking news as read. Multiple critical announcements are grouped with their count; **Details** opens their full text. Other home controls remain scrollable below the banners. Expiry, withdrawal, platform filtering and the installed version determine when a banner disappears; ordinary informational/warning messages remain in the news window.

## Publish a service announcement

Edit [`announcements.json`](../announcements.json) in the repository's **main** branch. This does not require an FST release, a separate server or a working Ryuu API. Only merged/published changes to that file reach users; a file on a feature branch does not. GitHub's CDN may add a short delay to the polling interval. The first FST version containing this feature must be installed before a user can receive messages.

Example (replace the dates before publishing; do not publish an outage that has not happened):

```json
{
  "schemaVersion": 1,
  "announcements": [
    {
      "id": "ryuu-outage-2026-12-02",
      "startsAt": "2026-12-02T13:00:00Z",
      "expiresAt": "2026-12-04T13:00:00Z",
      "severity": "critical",
      "platforms": ["linux", "windows"],
      "title": {
        "en": "Ryuu is temporarily unavailable",
        "ru": "Ryuu временно недоступен",
        "be": "Ryuu часова недаступны"
      },
      "body": {
        "en": "Game downloads are unavailable. We are waiting for the service to recover.",
        "ru": "Скачивание игр недоступно. Ожидаем восстановления сервиса.",
        "be": "Спампоўванне гульняў недаступнае. Чакаем аднаўлення сэрвісу."
      },
      "url": "https://github.com/superhe11/Fast-Steam-Tools/issues"
    }
  ]
}
```

- `id`: unique, permanent identifier, up to 100 ASCII letters/digits/periods/underscores/hyphens, beginning with a letter or digit. Keep it when fixing typos. Use a new ID when users should receive another notification, including a recovery message.
- `startsAt`, `expiresAt`: required ISO 8601 timestamps with UTC (`Z`) or explicit offset; the end is exclusive and must follow the start. Choose a realistic expiry so an offline client does not keep showing an old incident indefinitely.
- `severity`: `info`, `warning`, or `critical`. Critical/warning announcements appear first.
- `platforms`: one or both of `linux`, `windows`.
- `title`, `body`: dictionaries keyed by locale code. English (`en`) is required and is the fallback independently for each field. Titles allow 160 characters and bodies 8,000 per translation. Text is plain text; HTML/Markdown/scripts are not executed.
- `url`: optional HTTPS link opened only when the user clicks **Details**. It cannot run commands or install an update.

There may be up to 100 announcements, with no duplicate IDs. Run `dotnet run --project tests/Fst.Tests/Fst.Tests.csproj -c Release` before publishing: it validates the actual repository feed with the production parser. An invalid feed is rejected as a whole; clients keep the previous valid feed until messages expire. Publish an empty `announcements` array to withdraw all notices, or remove only the resolved incident. Clients that remain offline retain that incident until its expiry. Add a new recovery message if users should be explicitly informed.

## New versions

Publish a GitHub Release through the existing [release process](RELEASING.md). FST queries the 30 most recent published releases and compares numeric `vMAJOR.MINOR.PATCH` (or `MAJOR.MINOR.PATCH`) tags with its own assembly version. Drafts and alpha/beta/RC tags are ignored. Ordinary `v0.x.y` releases are included even when GitHub marks them as prereleases, matching this project's release workflow. The highest applicable version is shown, with a link to the project's release page and installation instructions. FST does not automatically download or replace application files.

## Offline behavior and local state

The announcements file is read from `raw.githubusercontent.com/superhe11/Fast-Steam-Tools/main/announcements.json`; releases come from `api.github.com/repos/superhe11/Fast-Steam-Tools/releases?per_page=30`. Neither request uses Steam/Ryuu credentials or needs a GitHub token. The two sources fail independently; a Ryuu outage cannot block them. A GitHub/network outage can delay new messages. Each source request has a 15-second deadline covering headers and body and a 1 MiB response limit. Concurrent manual/background checks share a single operation.

Received feeds and read IDs are cached in `news.json` inside FST's platform data directory. Expiry and platform filters still apply without a network connection. A cache or network error is shown inside the news window and does not prevent game installation. A cache write failure preserves messages/read state for the running session but may cause unread notifications after restarting. The news mechanism is informational; it does not change installation behavior or disable Ryuu operations remotely.
