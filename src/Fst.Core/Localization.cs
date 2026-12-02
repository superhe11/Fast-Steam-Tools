using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Fst.Core;

public sealed record LanguageInfo(string Code, string Name, string SteamLanguage);

public static class Localization
{
    private sealed record Locale(LanguageInfo Info, Dictionary<string, string> Messages, Dictionary<string, string> Store);
    private sealed record Catalog(IReadOnlyDictionary<string, Locale> Locales, IReadOnlyDictionary<string, string> Sources,
        IReadOnlyList<LanguageInfo> Languages, IReadOnlyList<string> Errors);

    private static volatile Catalog catalog = LoadCatalog([Path.Combine(AppContext.BaseDirectory, "locales")]);
    private static volatile string language = "ru";
    public static IReadOnlyList<LanguageInfo> AvailableLanguages => catalog.Languages;
    public static IReadOnlyList<string> LoadErrors => catalog.Errors;
    public static string SteamLanguage
    {
        get
        {
            var current = catalog;
            return Selected(current, Language).Info.SteamLanguage;
        }
    }
    public static string Language
    {
        get => language;
        set
        {
            var next = value is not null && catalog.Locales.ContainsKey(value) ? value.ToLowerInvariant() : "ru";
            if (next == language)
                return;
            language = next;
            Changed?.Invoke();
        }
    }
    public static event Action? Changed;

    /// <summary>Loads bundled locales, then overrides from directories in priority order. Missing directories are allowed.</summary>
    public static void Reload(params string[] directories)
    {
        catalog = LoadCatalog(directories);
        if (!catalog.Locales.ContainsKey(language))
            language = "ru";
        Changed?.Invoke();
    }

    public static string T(string text) => Translate(catalog, Language, text);
    public static string F(string text, params object?[] values) => string.Format(CultureInfo.InvariantCulture, T(text), values.Select(v => v is string s ? T(s) : v).ToArray());

    /// <summary>The store receives its labels from the same catalog as the desktop UI.</summary>
    public static IReadOnlyDictionary<string, string> StoreTranslations
    {
        get
        {
            var current = catalog;
            var selected = Language;
            return new ReadOnlyDictionary<string, string>(current.Locales.Values.SelectMany(locale => locale.Store.Keys).Distinct(StringComparer.Ordinal)
                .ToDictionary(key => key, key => Translate(current, selected, key), StringComparer.Ordinal));
        }
    }

    private static Locale Selected(Catalog current, string selected) => current.Locales.TryGetValue(selected, out var locale) ? locale : current.Locales["ru"];

    private static string Translate(Catalog current, string selected, string text)
    {
        if (current.Sources.TryGetValue(text, out var source))
        {
            if (Selected(current, selected).Messages.TryGetValue(source, out var translated))
                return translated;
            if (current.Locales["en"].Messages.TryGetValue(source, out var english))
                return english;
            return source;
        }
        var colon = text.IndexOf(": ", StringComparison.Ordinal);
        if (colon > 0 && text[..colon].EndsWith("Exception", StringComparison.Ordinal))
            return text[..(colon + 2)] + Translate(current, selected, text[(colon + 2)..]);
        return text;
    }

    private static Catalog LoadCatalog(IEnumerable<string> directories)
    {
        var locales = new Dictionary<string, Locale>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        var assembly = typeof(Localization).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames().Where(name => name.StartsWith("Fst.Core.Locales.", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            var locale = ReadLocale(stream);
            locales.Add(locale.Info.Code, locale);
        }
        // Preserve bundled labels for stored logs even when an external catalog overrides their translations.
        var bundledSources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var locale in locales.Values)
            foreach (var pair in locale.Messages)
                bundledSources.TryAdd(pair.Value, pair.Key);
        using (var stream = assembly.GetManifestResourceStream("Fst.Core.LocalizationAliases.json")!)
        using (var aliases = JsonDocument.Parse(stream))
            foreach (var pair in aliases.RootElement.EnumerateObject())
                foreach (var alias in pair.Value.EnumerateArray())
                    bundledSources.TryAdd(alias.GetString()!, pair.Name);

        foreach (var directory in directories.Distinct(StringComparer.Ordinal))
        {
            try
            {
                if (!Directory.Exists(directory))
                    continue;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal))
                {
                    try
                    {
                        using var stream = File.OpenRead(path);
                        var locale = ReadLocale(stream);
                        if (!seen.Add(locale.Info.Code))
                            throw new InvalidDataException("Duplicate locale code in directory.");
                        if (locales.TryGetValue(locale.Info.Code, out var bundled))
                        {
                            var messages = new Dictionary<string, string>(bundled.Messages, StringComparer.Ordinal);
                            var store = new Dictionary<string, string>(bundled.Store, StringComparer.Ordinal);
                            foreach (var pair in locale.Messages)
                                messages[pair.Key] = pair.Value;
                            foreach (var pair in locale.Store)
                                store[pair.Key] = pair.Value;
                            locale = locale with
                            {
                                Messages = messages,
                                Store = store
                            };
                        }
                        locales[locale.Info.Code] = locale;
                    }
                    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException)
                    {
                        errors.Add(path + ": " + e.Message);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add(directory + ": " + e.Message);
            }
        }
        // Stored events from older builds retain the old loader name.
        foreach (var locale in locales.Values)
            foreach (var pair in locale.Messages.Where(pair => pair.Key.Contains("BetterSteamTools", StringComparison.Ordinal)).ToArray())
                locale.Messages.TryAdd(pair.Key.Replace("BetterSteamTools", "OpenSteamTool", StringComparison.Ordinal), pair.Value.Replace("BetterSteamTools", "OpenSteamTool", StringComparison.Ordinal));

        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in locales.Values.SelectMany(locale => locale.Messages.Keys))
            sources.TryAdd(key, key);
        foreach (var pair in bundledSources)
            sources.TryAdd(pair.Key, pair.Value);
        // Resolve current control labels back to their English source on a runtime language switch.
        foreach (var locale in locales.Values)
            foreach (var pair in locale.Messages)
                sources.TryAdd(pair.Value, pair.Key);
        foreach (var pair in sources.Where(pair => pair.Key.Contains("BetterSteamTools", StringComparison.Ordinal)).ToArray())
            sources.TryAdd(pair.Key.Replace("BetterSteamTools", "OpenSteamTool", StringComparison.Ordinal), pair.Value.Replace("BetterSteamTools", "OpenSteamTool", StringComparison.Ordinal));
        return new Catalog(new ReadOnlyDictionary<string, Locale>(locales), new ReadOnlyDictionary<string, string>(sources),
            Array.AsReadOnly(locales.Values.Select(locale => locale.Info).OrderBy(info => info.Code == "ru" ? 0 : info.Code == "en" ? 1 : 2).ThenBy(info => info.Code, StringComparer.Ordinal).ToArray()), errors.AsReadOnly());
    }

    private static Locale ReadLocale(Stream stream)
    {
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("A locale must be a JSON object.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!fields.Add(property.Name) || property.Name is not ("code" or "name" or "steamLanguage" or "messages" or "store"))
                throw new InvalidDataException("Unknown or duplicate locale field: " + property.Name);
        string Required(string key)
        {
            if (!root.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                throw new InvalidDataException("Missing locale field: " + key);
            return value.GetString()!;
        }
        var code = Required("code").ToLowerInvariant();
        if (!Regex.IsMatch(code, "^[a-z]{2,3}(-[a-z0-9]{2,8})*$", RegexOptions.CultureInvariant))
            throw new InvalidDataException("Invalid locale code.");
        var name = Required("name");
        var steam = root.TryGetProperty("steamLanguage", out _) ? Required("steamLanguage") : "english";
        if (!Regex.IsMatch(steam, "^[a-z]+$", RegexOptions.CultureInvariant))
            throw new InvalidDataException("Invalid Steam language.");
        Dictionary<string, string> ReadMessages(string section)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!root.TryGetProperty(section, out var values))
                return result;
            if (values.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid locale section: " + section);
            foreach (var pair in values.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(pair.Name) || pair.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pair.Value.GetString()))
                    throw new InvalidDataException("Empty or invalid translation: " + pair.Name);
                var translated = pair.Value.GetString()!;
                if (!FormatArguments(pair.Name).SetEquals(FormatArguments(translated)))
                    throw new InvalidDataException("Translation placeholders differ: " + pair.Name);
                if (!result.TryAdd(pair.Name, translated))
                    throw new InvalidDataException("Duplicate translation: " + pair.Name);
            }
            return result;
        }
        var messages = ReadMessages("messages");
        var store = ReadMessages("store");
        foreach (var pair in store)
            if (!messages.TryAdd(pair.Key, pair.Value))
                throw new InvalidDataException("Translation appears in both sections: " + pair.Key);
        return new Locale(new LanguageInfo(code, name, steam), messages, store);
    }

    private static HashSet<int> FormatArguments(string text)
    {
        _ = CompositeFormat.Parse(text);
        var result = new HashSet<int>();
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '{')
                continue;
            if (index + 1 < text.Length && text[index + 1] == '{')
            {
                index++;
                continue;
            }
            var start = ++index;
            while (index < text.Length && char.IsAsciiDigit(text[index]))
                index++;
            result.Add(int.Parse(text[start..index], CultureInfo.InvariantCulture));
        }
        return result;
    }
}
