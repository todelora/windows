using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using HeyGenda.Core.Cloud;
using HeyGenda.Core.Cloud.Adaptive;

namespace HeyGenda.App.Cloud;

/// <summary>
/// Settings → Cloud → Sync schedule (adaptive sync, BL-098): the account's preference in the <c>sync.preferences</c>
/// settings namespace, shared by every device of the account. Plain WPF controls with the app's styles, so keyboard
/// (Tab, arrows, Space), Narrator names and contrast themes work as everywhere else. A server that does not offer the
/// preference shows a note instead. Self-contained: the Cloud page adds it with one call.
/// </summary>
public static class SyncScheduleUi
{
    public static async Task AddAsync(StackPanel page, CloudController cloud)
    {
        if (cloud.Adaptive is not { } adaptive || cloud.Engine is not { } engine || await engine.TenantAsync() is not { } tenant)
            return;
        var section = new StackPanel();
        page.Children.Add(section);
        await RenderAsync(section, adaptive, tenant, null);
    }

    private static async Task RenderAsync(StackPanel section, AdaptiveSyncDriver adaptive, string tenant, string? message)
    {
        section.Children.Clear();
        section.Children.Add(Dialogs.Subtitle("Sync schedule"));
        SyncPreference current;
        long version;
        try
        {
            (current, version) = await adaptive.Client.PreferenceAsync(tenant, CancellationToken.None);
        }
        catch (CloudApiException ex)
        {
            section.Children.Add(Dialogs.Note(ex.IsNetwork
                ? "The sync schedule cannot be loaded while the cloud is out of reach. Cloud Sync keeps its current schedule."
                : "This Todelora server does not offer a sync schedule yet. Cloud Sync runs every few minutes and shortly after each change."));
            return;
        }

        section.Children.Add(Dialogs.Note("Applies to all your devices. The server may sync faster for a while, for example when you use two devices at once; your choice stays as it is."));
        var mode = current.Mode;
        RadioButton Choice(SyncMode value, string label, string help)
        {
            var radio = new RadioButton
            {
                GroupName = "sync-schedule", IsChecked = mode == value, Margin = new Thickness(0, 0, 0, 8),
                Content = new StackPanel { Children = { new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, Dialogs.Note(help) } },
            };
            AutomationProperties.SetName(radio, label);
            AutomationProperties.SetHelpText(radio, help);
            radio.Checked += (_, _) => mode = value;
            section.Children.Add(radio);
            return radio;
        }

        var adaptiveChoice = Choice(SyncMode.Adaptive, "Adaptive (recommended)",
            "While this is the only device in use, changes are collected and synced at the interval below. With two devices open, changes sync within seconds.");
        Choice(SyncMode.Realtime, "Real-time", "Changes sync within seconds whenever a device is open. Uses more network and battery.");

        var interval = new ComboBox { Width = 240, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var minutes in SyncPreference.Intervals)
            interval.Items.Add(minutes == 60 ? "Every hour" : $"Every {minutes} minutes");
        interval.SelectedIndex = Math.Max(0, Array.IndexOf(SyncPreference.Intervals, current.IntervalMinutes));
        section.Children.Add(Dialogs.Labeled("Regular interval (Adaptive)", interval));
        void Follow() => interval.IsEnabled = adaptiveChoice.IsChecked == true;
        adaptiveChoice.Checked += (_, _) => Follow();
        adaptiveChoice.Unchecked += (_, _) => Follow();
        Follow();

        var status = Dialogs.Note(message ?? Describe(adaptive));
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        section.Children.Add(Dialogs.ButtonRow(Dialogs.Primary("Save schedule", async () =>
        {
            var next = new SyncPreference(mode, SyncPreference.Intervals[Math.Max(0, interval.SelectedIndex)]);
            try
            {
                await adaptive.Client.SavePreferenceAsync(tenant, next, version, CancellationToken.None);
                adaptive.RefreshPolicy(); // the server's policy follows at once, not at the next heartbeat
                await RenderAsync(section, adaptive, tenant, "Sync schedule saved.");
            }
            catch (CloudApiException ex) when (ex.Code == "VERSION_CONFLICT")
            {
                await RenderAsync(section, adaptive, tenant, "The schedule was changed on another device. This is the current choice; save again to change it.");
            }
            catch (CloudApiException ex)
            {
                status.Text = ex.IsNetwork ? "Not saved: the cloud cannot be reached right now." : "Not saved: " + ex.Message;
            }
        })));
        section.Children.Add(status);
    }

    /// <summary>What the schedule does right now, in words (never the policy's internals).</summary>
    private static string Describe(AdaptiveSyncDriver adaptive)
    {
        var now = DateTimeOffset.UtcNow;
        var schedule = adaptive.Schedule;
        if (schedule.Active(now) is not { } policy)
            return $"Now: syncing every {Minutes(schedule.SyncInterval(now))} and shortly after each change.";
        if (!policy.Batches)
            return "Now: changes sync within seconds.";
        return $"Now: syncing every {Minutes(schedule.SyncInterval(now))}.";
    }

    private static string Minutes(TimeSpan span) => span.TotalMinutes >= 1
        ? (Math.Round(span.TotalMinutes) == 1 ? "minute" : $"{Math.Round(span.TotalMinutes):0} minutes")
        : $"{Math.Round(span.TotalSeconds):0} seconds";
}
