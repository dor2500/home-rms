using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HomeRms.Controller.Models;
using HomeRms.Controller.Services;
using HomeRms.Shared.Localization;
using HomeRms.Shared.Network;
using HomeRms.Shared.Protocol;

namespace HomeRms.Controller.Views;

public partial class AiAgentView : UserControl
{
    private sealed class TargetOption
    {
        public MachineProfile? Machine { get; init; }
        public required string Label { get; init; }
        public override string ToString() => Label;
    }

    private FeatureContext? _ctx;
    private AiDiagnosticsService? _service;
    private Action<string, MachineProfile?>? _navigateTab;
    private Func<Task>? _rescanLan;
    private readonly ObservableCollection<AiChatMessage> _messages = [];
    private CancellationTokenSource? _cts;

    public AiAgentView()
    {
        InitializeComponent();
        MessagesList.ItemsSource = _messages;
    }

    public void Initialize(FeatureContext ctx, Action<string, MachineProfile?> navigateTab, Func<Task> rescanLan)
    {
        _ctx = ctx;
        _service = new AiDiagnosticsService(ctx);
        _navigateTab = navigateTab;
        _rescanLan = rescanLan;
        RefreshTargets();
        AddWelcomeMessage();
    }

    public void OnShown()
    {
        RefreshTargets();
    }

    public async Task DiagnoseFromOutsideAsync(MachineProfile? target, AiDiagnosticFocus focus, bool scanAll)
    {
        RefreshTargets();
        if (target is not null && !scanAll)
        {
            var match = (TargetCombo.ItemsSource as IEnumerable<TargetOption>)?.FirstOrDefault(i => i.Machine == target);
            if (match is not null) TargetCombo.SelectedItem = match;
        }
        else if (scanAll)
        {
            TargetCombo.SelectedIndex = 0;
        }

        string prompt;
        if (scanAll)
        {
            prompt = L.IsHebrew ? "תסרוק את כל המחשבים המנותקים או התקולים" : "Scan all offline and unhealthy PCs";
        }
        else
        {
            var name = target?.DisplayTitle ?? (L.IsHebrew ? "המחשב הנבחר" : "selected PC");
            prompt = focus switch
            {
                AiDiagnosticFocus.Services => L.IsHebrew ? $"תבדוק שירותים עצורים ושגיאות ב-{name}" : $"Check stopped services and errors on {name}",
                AiDiagnosticFocus.Performance => L.IsHebrew ? $"תבדוק עומס מעבד, זיכרון ודיסק ב-{name}" : $"Check CPU, RAM and disk space on {name}",
                AiDiagnosticFocus.Events => L.IsHebrew ? $"תבדוק שגיאות אחרונות ביומן האירועים של {name}" : $"Check recent error logs on {name}",
                _ => L.IsHebrew ? $"{name} לא עובד, תבדוק למה" : $"{name} is not working, check why",
            };
        }
        await RunPromptAsync(prompt);
    }

    private void RefreshTargets()
    {
        if (_ctx is null) return;
        var prev = (TargetCombo.SelectedItem as TargetOption)?.Machine;
        var items = new List<TargetOption>
        {
            new() { Machine = null, Label = L.T("Auto-detect from message") },
        };
        foreach (var m in _ctx.Machines)
            items.Add(new TargetOption { Machine = m, Label = $"{m.DisplayTitle} ({m.Host})" });

        TargetCombo.ItemsSource = items;
        TargetCombo.SelectedItem = items.FirstOrDefault(i => i.Machine == prev) ?? items[0];
    }

    private void AddWelcomeMessage()
    {
        if (_messages.Count > 0) return;
        _messages.Add(new AiChatMessage
        {
            IsUser = false,
            Sender = L.IsHebrew ? "סוכן AI (מקומי ללא API)" : "AI Diagnostics Agent (Local / No API)",
            Timestamp = DateTime.Now.ToString("HH:mm:ss"),
            Severity = AiDiagnosisSeverity.Info,
            StatusBadge = L.T("Ready"),
            Body = L.IsHebrew
                ? "היי! אני סוכן האבחון המקומי של Home RMS (ללא צורך ב-API חיצוני).\nאפשר לשאול אותי בעברית או באנגלית, למשל:\n• \"מחשב סלון לא עובד תבדוק למה\"\n• \"תבדוק עומס מעבד וזיכרון במחשב הראשי\"\n• \"תסרוק את כל המחשבים המנותקים\""
                : "Hi! I'm the built-in local Home RMS Diagnostics Agent (no external API required).\nAsk me in English or Hebrew, for example:\n• \"PC-Salon is not working, check why\"\n• \"Check high CPU and RAM on Desktop\"\n• \"Scan all offline or unhealthy PCs\"",
        });
    }

    private void OnClearChatClick(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        _messages.Clear();
        AddWelcomeMessage();
    }

    private async void OnQuickPromptClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        var target = (TargetCombo.SelectedItem as TargetOption)?.Machine ?? _ctx?.FocusedEndpoint();
        var name = target?.DisplayTitle ?? (L.IsHebrew ? "המחשב הנבחר" : "selected PC");

        var text = tag switch
        {
            "diagnose" => L.IsHebrew ? $"{name} לא עובד, תבדוק למה" : $"{name} is not working, check why",
            "scan-all" => L.IsHebrew ? "תסרוק את כל המחשבים המנותקים או התקולים" : "Scan all offline and unhealthy PCs",
            "perf" => L.IsHebrew ? $"תבדוק עומס מעבד, זיכרון ודיסק ב-{name}" : $"Check CPU, RAM and disk space on {name}",
            "services" => L.IsHebrew ? $"תבדוק שירותים עצורים ושגיאות ב-{name}" : $"Check stopped services and recent errors on {name}",
            _ => L.IsHebrew ? "תבדוק מצב מערכת" : "Check system health",
        };
        await RunPromptAsync(text);
    }

    private async void OnSendClick(object sender, RoutedEventArgs e)
    {
        var text = PromptBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        PromptBox.Text = "";
        await RunPromptAsync(text);
    }

    private async void OnPromptKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            var text = PromptBox.Text.Trim();
            if (string.IsNullOrEmpty(text)) return;
            PromptBox.Text = "";
            await RunPromptAsync(text);
        }
    }

    private async Task RunPromptAsync(string prompt)
    {
        if (_service is null || _ctx is null) return;

        var preferHebrew = L.IsHebrew || AiDiagnosticsService.ContainsHebrew(prompt);
        _messages.Add(new AiChatMessage
        {
            IsUser = true,
            Sender = L.T("You"),
            Timestamp = DateTime.Now.ToString("HH:mm:ss"),
            Body = prompt,
        });
        ChatScroll.ScrollToEnd();

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        SendBtn.IsEnabled = false;
        ProgressText.Visibility = Visibility.Visible;
        var progress = new Progress<string>(msg => ProgressText.Text = msg);

        try
        {
            var explicitTarget = (TargetCombo.SelectedItem as TargetOption)?.Machine;
            var (targets, focus, _) = _service.ParseIntent(prompt, explicitTarget);

            if (targets.Count == 0)
            {
                _messages.Add(new AiChatMessage
                {
                    IsUser = false,
                    Sender = preferHebrew ? "סוכן AI (מקומי ללא API)" : "AI Diagnostics Agent (Local / No API)",
                    Timestamp = DateTime.Now.ToString("HH:mm:ss"),
                    Severity = AiDiagnosisSeverity.Warning,
                    StatusBadge = preferHebrew ? "אין יעד" : "No Target",
                    Body = preferHebrew
                        ? "לא זיהיתי איזה מחשב לבדוק. בחר מחשב מהרשימה למעלה או כתוב את שמו בהודעה (או הוסף מחשב דרך 'סרוק LAN')."
                        : "I couldn't identify which endpoint to check. Pick one from the Target dropdown above or include its name/IP in your message.",
                });
                return;
            }

            foreach (var target in targets)
            {
                var reply = await _service.DiagnoseEndpointAsync(target, focus, preferHebrew, progress, ct);
                _messages.Add(reply);
                ChatScroll.ScrollToEnd();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _messages.Add(new AiChatMessage
            {
                IsUser = false,
                Sender = "AI Diagnostics Agent",
                Timestamp = DateTime.Now.ToString("HH:mm:ss"),
                Severity = AiDiagnosisSeverity.Critical,
                StatusBadge = "Error",
                Body = ex.Message,
            });
        }
        finally
        {
            SendBtn.IsEnabled = true;
            ProgressText.Visibility = Visibility.Collapsed;
            ProgressText.Text = "";
            ChatScroll.ScrollToEnd();
        }
    }

    private async void OnSuggestedActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not AiSuggestedAction act || _ctx is null) return;
        btn.IsEnabled = false;
        try
        {
            switch (act.Kind)
            {
                case AiActionKind.WakeOnLan when act.Target is not null:
                {
                    var mac = PowerActions.NormalizeMac(act.Target.MacAddress);
                    if (mac is not null)
                    {
                        await WakeOnLan.SendAsync(mac);
                        _ctx.Log("WAKE", $"AI Agent sent Wake-on-LAN to {act.Target.DisplayTitle} ({mac}).");
                        AddResultNote(L.T("Sent Wake-on-LAN magic packet to {0} ({1}).", act.Target.DisplayTitle, mac), AiDiagnosisSeverity.Healthy);
                    }
                    break;
                }
                case AiActionKind.StartService when act.Target is not null && !string.IsNullOrWhiteSpace(act.Argument):
                {
                    var res = await _ctx.Pool.CallAsync(act.Target, interactive: true,
                        c => c.SystemOpAsync(new SystemOpRequest { Area = "services", Action = "start", Target = act.Argument }).ResponseAsync);
                    _ctx.Log("SYSTEM", $"AI Agent started service '{act.Argument}' on {act.Target.DisplayTitle}: {res.Message}");
                    AddResultNote($"{act.Argument}: {res.Message}", res.Success ? AiDiagnosisSeverity.Healthy : AiDiagnosisSeverity.Critical);
                    break;
                }
                case AiActionKind.RunQuickScript when act.Target is not null && !string.IsNullOrWhiteSpace(act.Argument):
                {
                    var (runs, done) = _ctx.Scripts.Start([act.Target], ScriptShell.PowerShell, act.Argument, $"AI Fix: {act.Label}", TimeSpan.FromSeconds(45), CancellationToken.None);
                    await done;
                    var r = runs.FirstOrDefault();
                    var ok = r?.State == ScriptRunState.Succeeded;
                    AddResultNote($"{act.Label} ({act.Target.DisplayTitle}): {(ok ? r!.Output.Trim() : r?.Summary ?? "Failed")}", ok ? AiDiagnosisSeverity.Healthy : AiDiagnosisSeverity.Warning);
                    break;
                }
                case AiActionKind.RestartEndpoint when act.Target is not null:
                {
                    var msg = await PowerActions.ExecuteAsync(PowerActions.Restart, act.Target, _ctx.Pool, _ctx.Agentless, CancellationToken.None);
                    AddResultNote(msg, AiDiagnosisSeverity.Warning);
                    break;
                }
                case AiActionKind.OpenTab when !string.IsNullOrWhiteSpace(act.Argument):
                    _navigateTab?.Invoke(act.Argument, act.Target);
                    break;
                case AiActionKind.RescanLan when _rescanLan is not null:
                    await _rescanLan();
                    RefreshTargets();
                    break;
            }
        }
        catch (Exception ex)
        {
            AddResultNote(AgentErrors.Describe(ex), AiDiagnosisSeverity.Critical);
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private void AddResultNote(string text, AiDiagnosisSeverity sev)
    {
        _messages.Add(new AiChatMessage
        {
            IsUser = false,
            Sender = L.IsHebrew ? "פעולת סוכן AI" : "AI Agent Action",
            Timestamp = DateTime.Now.ToString("HH:mm:ss"),
            Severity = sev,
            StatusBadge = sev == AiDiagnosisSeverity.Healthy ? L.T("Done") : L.T("Action"),
            Body = string.IsNullOrWhiteSpace(text) ? L.T("Completed.") : text,
        });
        ChatScroll.ScrollToEnd();
    }
}
