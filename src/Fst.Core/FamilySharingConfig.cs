using System.Text;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace Fst.Core;

/// <summary>Edits only the experimental section; unrelated TOML and user choices are preserved.</summary>
public static class FamilySharingConfig
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static string PathFor(string steamRoot) => Path.Combine(steamRoot, "opensteamtool.toml");
    private static (string Text, TomlTable Table) Read(string steamRoot)
    {
        var path = PathFor(steamRoot);
        RejectLinks(path);
        var text = File.Exists(path) ? Utf8.GetString(File.ReadAllBytes(path)) : "";
        try
        {
            var input = text.TrimStart('\uFEFF');
            Tomlyn.Parsing.SyntaxParser.ParseStrict(input, validate: true);
            var root = TomlSerializer.Deserialize<TomlTable>(input) ?? new TomlTable();
            var table = root.TryGetValue("family_sharing", out var value)
                ? value as TomlTable ?? throw new InvalidDataException("Invalid family_sharing configuration.") : new TomlTable();
            foreach (var key in new[] { "experimental_presence_filter", "all_lua_apps", "all_family_apps" })
                if (table.TryGetValue(key, out var item) && item is not bool)
                    throw new InvalidDataException("Invalid family_sharing setting: " + key);
            if (table.TryGetValue("appids", out var ids) && ids is not TomlArray)
                throw new InvalidDataException("Invalid family_sharing appids.");
            return (text, table);
        }
        catch (TomlException e) { throw new InvalidDataException("Invalid opensteamtool.toml. The existing file was preserved.", e); }
    }
    public static void Validate(string steamRoot) => Read(steamRoot);
    public static bool Enabled(string steamRoot) => Read(steamRoot).Table.TryGetValue("experimental_presence_filter", out var value) && value is true;
    public static bool EnsureDefaults(string steamRoot, string backupRoot) => Update(steamRoot, backupRoot, null);
    public static bool SetEnabled(string steamRoot, string backupRoot, bool enabled) => Update(steamRoot, backupRoot, enabled);

    private static bool Update(string steamRoot, string backupRoot, bool? enabled)
    {
        var (text, table) = Read(steamRoot);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var section = Regex.Match(text, @"(?m)^[ \t]*\[family_sharing\][ \t]*(?:#[^\r\n]*)?\r?$");
        if (table.Count > 0 && !section.Success)
            throw new InvalidDataException("Use a [family_sharing] section before changing its settings in FST.");
        var additions = new List<string>();
        var hasManualIds = table.TryGetValue("appids", out var ids) && ids is TomlArray { Count: > 0 };
        foreach (var (key, value) in new[] {
            ("experimental_presence_filter", (enabled ?? true) ? "true" : "false"),
            ("all_lua_apps", hasManualIds ? "false" : "true"),
            ("all_family_apps", "false"), ("appids", "[]") })
            if (!table.ContainsKey(key))
                additions.Add(key + " = " + value);
        var updated = text;
        if (enabled is { } flag && table.ContainsKey("experimental_presence_filter"))
        {
            var end = Regex.Match(text[(section.Index + section.Length)..], @"(?m)^[ \t]*\[");
            var length = end.Success ? section.Length + end.Index : text.Length - section.Index;
            var body = text.Substring(section.Index, length);
            var pattern = @"(?m)^([ \t]*experimental_presence_filter[ \t]*=[ \t]*)(?:true|false)([ \t]*(?:#[^\r\n]*)?)(\r?)$";
            if (Regex.Matches(body, pattern).Count != 1)
                throw new InvalidDataException("Cannot safely edit the family sharing switch.");
            var replacement = Regex.Replace(body, pattern, m => m.Groups[1].Value + (flag ? "true" : "false") + m.Groups[2].Value + m.Groups[3].Value);
            updated = text.Remove(section.Index, length).Insert(section.Index, replacement);
        }
        if (additions.Count > 0)
        {
            var lines = string.Join(newline, additions) + newline;
            updated = section.Success ? updated.Insert(section.Index + section.Length, newline + lines)
                : updated + (updated.Length > 0 ? newline + newline : "") + "[family_sharing]" + newline + lines;
        }
        if (updated == text)
            return false;
        // Validate the completed text before backing up or writing anything.
        Tomlyn.Parsing.SyntaxParser.ParseStrict(updated.TrimStart('\uFEFF'), validate: true);
        RejectLinks(backupRoot);
        Directory.CreateDirectory(backupRoot);
        var path = PathFor(steamRoot);
        if (File.Exists(path))
            File.Copy(path, Path.Combine(backupRoot, "family-config-" + Guid.NewGuid().ToString("N") + ".toml"));
        var temporary = path + ".fst-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, Utf8.GetBytes(updated));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return true;
    }
    private static void RejectLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The loader configuration path contains a link: " + current);
    }
}
