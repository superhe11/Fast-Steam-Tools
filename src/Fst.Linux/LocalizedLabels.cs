using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;

namespace Fst.Linux;

internal static class LocalizedLabels
{
    private sealed class State(string key)
    {
        public string Key = key;
        public bool Applying;
    }
    private static readonly ConditionalWeakTable<Control, State> states = new();

    public static T Bind<T>(T control, string key) where T : Control
    {
        Set(control, key);
        return control;
    }

    public static void Set(Control control, string key)
    {
        var state = states.GetValue(control, c =>
        {
            var created = new State(key);
            c.PropertyChanged += (_, e) =>
            {
                if (!created.Applying && (e.Property == TextBlock.TextProperty || e.Property == ContentControl.ContentProperty))
                    created.Key = e.NewValue as string ?? "";
            };
            return created;
        });
        state.Key = key;
        Translate(control);
    }

    public static void Translate(Control control)
    {
        if (!states.TryGetValue(control, out var state))
            return;
        state.Applying = true;
        try
        {
            if (control is TextBlock text)
                text.Text = L.T(state.Key);
            else if (control is ContentControl content)
                content.Content = L.T(state.Key);
        }
        finally { state.Applying = false; }
    }
}
