# FST localization

[Русский](LOCALIZATION.ru.md)

Languages are defined in UTF-8 JSON files under `src/Fst.Core/Locales/`:
`ru.json` (Русский), `en.json` (English), and `be.json` (Беларуская). They are
automatically embedded in `Fst.Core`, including single-file Windows and Linux
builds and the Windows installer. The UI builds its language list from the
catalog, so adding a language does not require changing the language selectors.

## Adding a language

1. Copy `en.json` to a file named after the new language code, such as `fr.json`.
2. Set `code` (`fr`, `pt-br`, etc.) and `name`, using the language's native name.
3. Translate the **values** in `messages` and `store`, keeping the English keys unchanged.
4. Set `steamLanguage` to the language name used by the Steam API for game titles.
   The default is `english`. The Belarusian catalog uses `russian`, so game titles
   are requested in Russian.
5. Run `dotnet run --project tests/Fst.Tests/Fst.Tests.csproj -c Release`
   and `node --test tests/store-script.test.cjs`.

A minimal external catalog:

```json
{
  "code": "fr",
  "name": "Français",
  "steamLanguage": "french",
  "messages": {
    "Back": "Retour",
    "Lua scripts removed: {0}": "Scripts Lua supprimés : {0}"
  },
  "store": {
    "Connect Ryuu": "Connecter Ryuu"
  }
}
```

`messages` contains strings for application windows, the installer, errors, and
logs. `store` contains strings for UI elements injected into the Steam store;
these are also available from C# through `Localization.T`. Each key must appear
in only one section. `StoreScript.js` has no separate translation dictionaries:
both backends supply the selected strings in the `status.translations` response.

## Adding a language without rebuilding

At startup, the application reads `*.json` files first from `locales/` next to
the executable, then from the user's directory:

- Windows: `%LOCALAPPDATA%\FST\locales`.
- Linux: `${XDG_DATA_HOME:-$HOME/.local/share}/fst/locales`.

Place the file there and restart FST. The new language will appear in the
language selector, and the selection will be saved in settings. On Linux, open
**Settings → Language** using the gear button in the window header. The installer
reads the catalog next to its own executable. If `code` matches a bundled
language, the external file overrides only the strings it supplies; the user's
directory takes precedence over the application directory. Two files with the
same `code` in one directory are treated as an error: the first file in filename
order is used. Matching the filename to the code is recommended, but the language
is identified by the `code` field.

To load catalogs from code, use `Localization.Reload(params string[] directories)`:
bundled languages are always loaded, and directories are applied in the supplied
order. The method notifies `Changed` subscribers; files are not watched
automatically. Removing the selected language switches the application to Russian.

## Translation rules

- Keys use the original English phrases. Values in `en.json` match the keys;
  only values are translated in `ru.json`, `be.json`, and other locales.
  Calls to `Localization.T` and `Localization.F` also use English source text.
  For example: `"Bundle installation is currently available only on Linux.":
  "Усталяванне бандлаў пакуль даступнае толькі ў Linux."`.
  External catalogs using the old Russian keys must migrate to English keys.
- Preserve the set of arguments, such as `{0}` and `{1}`. You may reorder them.
  Write literal braces as `{{` and `}}`, and line breaks as `\n`.
- All bundled languages must have the same set of keys. An incomplete external
  language falls back to the English string, then to the original text.
- An unknown saved language code falls back to `ru`. Unknown strings remain
  unchanged. Already translated labels are recognized when switching languages;
  old Russian log templates and the OpenSteamTool name continue to be recognized.
  Identical English phrases share a single key; additional historical variants
  are stored in `LocalizationAliases.json`.
- Invalid JSON, metadata, duplicate keys, empty translations, or invalid format
  arguments cause the entire external file to be rejected. Other files continue
  to load; diagnostics are available through `Localization.LoadErrors` and are
  written to the application log. An error in a bundled catalog stops loading
  and should be caught by tests before release.
