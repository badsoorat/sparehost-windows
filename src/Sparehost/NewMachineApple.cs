using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sparehost.Engine;
using Sparehost.Engine.Apple;

namespace Sparehost;

// New virtual machine for macOS and iPhone: Apple's notice once, then the tool that makes and runs them, then the form.
public sealed partial class NewMachinePage
{
    /// <summary>What was found, kept until the person asks to look again.</summary>
    readonly Dictionary<GuestOS, AppleLook> looks = [];
    readonly HashSet<GuestOS> looking = [];
    readonly CancellationTokenSource leaving = new();
    /// <summary>The phone to link.</summary>
    PhoneEntry? linked;
    PhoneModel model = PhoneModel.All[0];
    /// <summary>A new phone rather than one that exists; null until the person chose.</summary>
    bool? wantsNew;

    bool IsApple => Words.HasOwnWindow(system);
    bool Making => system == GuestOS.IOS && (wantsNew ?? linked is null) && IPhoneKind.CanMake(services.Host);
    bool AppleReady => looks.TryGetValue(system, out var look) && look.Problem is null
        && (system == GuestOS.MacOS || (Making ? look.MakingProblem is null : linked is not null));

    // MARK: Apple's notice

    void Notice()
    {
        var text = Ui.Text(AppleNotice.Text(Words.Tool(system)));
        text.IsTextSelectionEnabled = true;
        text.MaxWidth = 560 * Ui.TextScale;
        text.HorizontalAlignment = HorizontalAlignment.Left;
        var card = new Border { Style = Ui.Style("PictureStyle"), CornerRadius = new CornerRadius(4), Child = text, Padding = new Thickness(16), Margin = new Thickness(0, 12, 0, 12) };
        var agree = Ui.Button("I understand, continue", () => { try { services.Apple.Agree(); Rebuild(); } catch (Exception error) { window.ShowError(error); } });
        Add(Ui.Column(4, Ui.Text(AppleNotice.Heading, "SubtitleTextBlockStyle"), Ui.Text("You are asked this once.", "SecondaryTextStyle"), card,
            Ui.Row(8, agree, Ui.Button("Cancel", () => Done?.Invoke()))));
    }

    // MARK: The tool

    void AppleForm()
    {
        if (!looks.TryGetValue(system, out var look)) { Looking(); return; }
        Tool(look);
        if (!look.Found) return;   // nothing to choose yet
        Add(SettingsPage.Section("Virtual machine"));
        Form();
    }

    void Looking()
    {
        Head($"Runs with {Words.Tool(system)}");
        var ring = new ProgressRing { IsActive = true, Width = 24, Height = 24, MinWidth = 24, MinHeight = 24 };
        Add(new SettingRow($"Looking for {Words.Tool(system)}…", "It also checks this computer, which can take some seconds", ring));
        Look(system);
    }

    void Head(string title)
    {
        Add(SettingsPage.Section(title));
        var note = Ui.Text(AppleWords.Experimental, "SecondaryCaptionStyle");
        note.Margin = new Thickness(0, 0, 0, 4);
        Add(note);
    }

    async void Look(GuestOS os)
    {
        if (!looking.Add(os)) return;
        AppleLook found;
        try { found = await services.Apple.LookAsync(os, leaving.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception error) { found = new(Words.Tool(os), "", false, null, $"Sparehost couldn't look for {Words.Tool(os)}: {Ui.Say(error)}", [], []); }
        looking.Remove(os);
        looks[os] = found;
        if (closed || system != os) return;
        FreePhones(found);
        UsualName();   // what the phone to link is called
        Rebuild();
    }

    void Tool(AppleLook look)
    {
        var again = Ui.Button("Check again", () => { looks.Remove(system); Rebuild(); });
        if (!look.Found)
        {
            Head(look.Page.Length == 0 ? $"Runs with {look.Tool}" : $"Needs {look.Tool}");
            // The address has a row of its own, to copy.
            Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Message = look.Problem!.Replace($" Its page: {look.Page}", "", StringComparison.Ordinal), ActionButton = again });
            if (look.Page.Length == 0) return;   // the looking itself failed
            var page = Ui.Text(look.Page, "SecondaryTextStyle");
            page.IsTextSelectionEnabled = true;
            page.MaxWidth = 420 * Ui.TextScale;
            Add(new SettingRow("Its page", "", page));
            return;
        }
        Head($"Runs with {look.Tool}");
        Add(new SettingRow($"{look.Tool} is on this computer", look.Version is { } version ? $"Version {version}" : "Version unknown", again, "\uE73E"));
        if (look.Problem is { } problem) Add(Note(InfoBarSeverity.Error, problem));
        if (look.Warnings.Count > 0) Add(Note(InfoBarSeverity.Warning, string.Join("\n", look.Warnings)));
    }

    static InfoBar Note(InfoBarSeverity severity, string text) => new() { IsOpen = true, IsClosable = false, Severity = severity, Message = text };

    // MARK: The phone

    /// <summary>The ones to choose from: a phone that another machine starts already isn't offered.</summary>
    List<PhoneEntry> FreePhones(AppleLook look)
    {
        var free = look.Phones.Where(phone => phone.UsedBy is null).ToList();
        linked = free.FirstOrDefault(phone => phone.Folder == linked?.Folder) ?? free.FirstOrDefault();
        return free;
    }

    /// <summary>One that exists, or a new one.</summary>
    void Phone(AppleLook look)
    {
        var free = FreePhones(look);
        if (IPhoneKind.CanMake(services.Host))
        {
            RadioButton link = new() { Content = "Link a phone you made", IsChecked = !Making }, make = new() { Content = "Make a new phone", IsChecked = Making };
            link.Checked += (_, _) => Choice(false);
            make.Checked += (_, _) => Choice(true);
            var both = Ui.Column(0, link, make);
            AutomationProperties.SetName(both, "Phone");
            Add(new SettingRow("Phone", $"A phone made with {look.Tool}, or a new one", both));
        }
        if (Making)
        {
            var models = IPhoneKind.Models;
            Add(new SettingRow("Device", "", Combo(models.Select(one => $"{one.Name} · iOS {one.Ios}"), models.ToList().IndexOf(model), i => { model = models[i]; UsualName(); })));
            Add(new SettingRow("Automatic setup", $"{look.Tool} downloads about {IPhoneChecks.DownloadToMake / 1_000_000_000} GB from Apple and makes the phone in the background. How long that takes depends on this computer and the internet.", icon: "\uE73E"));
            return;
        }
        if (free.Count == 0)
            Add(Note(InfoBarSeverity.Informational, look.Phones.Count == 0 ? $"{look.Tool} has no finished phone on this PC yet." : $"Every phone of {look.Tool} on this PC is used by a virtual machine already."));
        else
            Add(new SettingRow("Phone to link", "A virtual machine starts this phone", Combo(free.Select(phone => $"{phone.Name} · {phone.ModelName}"), free.FindIndex(phone => phone.Folder == linked?.Folder), i => { linked = free[i]; UsualName(); })));
    }

    void Choice(bool making)
    {
        if (Making == making) return;
        wantsNew = making;
        UsualName();
        Rebuild();
        // The one that was pressed is gone, and the keyboard with it.
        Ui.PostLast(() => Ui.Find<RadioButton>(form, one => one.IsChecked == true)?.Focus(FocusState.Programmatic));
    }
}
