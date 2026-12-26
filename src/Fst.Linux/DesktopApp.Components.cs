using Avalonia.Controls;
using Fst.Core;
using Fst.App;

namespace Fst.Linux;

public sealed partial class DesktopApp
{
    private ComponentHealth? health;
    private ComponentHealth? notifiedFailure;
    private DateTime nextComponentCheck;
    private bool checkingComponents;
    private Button? updateComponents;
    private CheckBox? automaticComponents;
    private TextBlock? componentStatus;
    private string? componentResult;
    private string? lastAutomaticError;

    private Control ComponentSettings()
    {
        automaticComponents = LocalizedLabels.Bind(new CheckBox { IsChecked = settings.AutoUpdateComponents },
            "Automatically update SLSsteam and LumaLinux");
        automaticComponents.IsCheckedChanged += (_, _) =>
        {
            var enabled = automaticComponents.IsChecked == true;
            if (settings.AutoUpdateComponents == enabled)
                return;
            settings.AutoUpdateComponents = enabled;
            try
            {
                settings.Save();
                nextComponentCheck = DateTime.MinValue;
                componentResult = null;
            }
            catch (Exception e)
            {
                settings.AutoUpdateComponents = !enabled;
                automaticComponents.IsChecked = !enabled;
                Notify(L.T(e.Message));
            }
        };
        componentStatus = Text("", 12, true);
        updateComponents = Button("Update components", () => RunUi(() => CheckComponents(true)));
        RenderComponents();
        return Card(Stack(automaticComponents,
            Text("FST checks every 6 hours while Steam is closed. It never closes Steam for an update.", 12, true),
            componentStatus, updateComponents));
    }

    private void RenderComponents()
    {
        if (!preferencesOpen || updateComponents == null)
            return;
        var supported = ComponentUpdates.SupportedPaths(settings);
        automaticComponents!.IsEnabled = !checkingComponents && (supported || settings.AutoUpdateComponents);
        updateComponents.IsEnabled = supported && !checkingComponents && !jobs.IsBusy;
        componentStatus!.Text = !supported ? L.T("Automatic updates require an unmodified user installation. Manage system packages and custom files separately.")
            : checkingComponents ? L.T("Checking…") : componentResult ?? health?.Message ?? "";
        componentStatus.IsVisible = componentStatus.Text.Length > 0;
    }

    private void MonitorComponents()
    {
        if (preview || exiting)
            return;
        health = ComponentHealth.Read();
        if (health is { Message.Length: > 0 } && health != notifiedFailure)
        {
            notifiedFailure = health;
            JobService.Log("{0}", health.Message);
            Notify(health.Message);
        }
        if (settings.AutoUpdateComponents && ComponentUpdates.SupportedPaths(settings) && health == null
            && !jobs.IsBusy && !checkingComponents && DateTime.UtcNow >= nextComponentCheck)
            RunUi(() => CheckComponents(false));
    }

    private async Task CheckComponents(bool manual)
    {
        if (checkingComponents || preview)
            return;
        using var lease = jobs.BeginMaintenance();
        checkingComponents = true;
        RenderComponents();
        try
        {
            if (await Task.Run(SteamControl.SteamRunning))
            {
                nextComponentCheck = DateTime.UtcNow.AddSeconds(30);
                componentResult = L.T("Close Steam to update components.");
                if (manual)
                    Notify(componentResult);
                return;
            }
            nextComponentCheck = DateTime.UtcNow.AddHours(6);
            var result = await Task.Run(() => ComponentUpdates.UpdateAsync(settings, stopping.Token));
            componentResult = result ?? L.T("Components are up to date.");
            lastAutomaticError = null;
            if (result != null)
            {
                JobService.Log("{0}", result);
                Notify(result);
            }
        }
        catch (Exception e)
        {
            nextComponentCheck = DateTime.UtcNow.AddHours(1);
            if (e is IncompleteRollbackException)
            {
                nextComponentCheck = DateTime.MaxValue;
                settings.AutoUpdateComponents = false;
                BatchReporting.TryLog(settings.Save);
                if (automaticComponents != null)
                    automaticComponents.IsChecked = false;
            }
            componentResult = e switch
            {
                IncompleteRollbackException or InvalidOperationException => L.T(e.Message),
                InvalidDataException when e.Message == L.T("Component checksum mismatch. No files were replaced.") => e.Message,
                OperationCanceledException or HttpRequestException => L.T("Component download failed. Check your connection and try again."),
                _ => L.T("Component update failed. Check the installation and file permissions.")
            };
            JobService.Log("{0}", componentResult);
            if (manual || e is IncompleteRollbackException || lastAutomaticError != componentResult)
                Notify(componentResult);
            lastAutomaticError = componentResult;
        }
        finally { checkingComponents = false; }
    }
}
