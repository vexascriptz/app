using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoftReset.Core.Diagnostics;
using SoftReset.Core.Models;
using SoftReset.Core.Platform;
using SoftReset.Core.Reports;
using SoftReset.Core.Safety;
using SoftReset.Core.Sessions;

namespace SoftReset.App.ViewModels;

/// <summary>
/// Optional before/after report for a customer: type what's wrong, Start (saves a "before" scan),
/// fix things anywhere in the app, then Finish (scans again and makes a PDF listing every change
/// made in between). Stays out of the way when it isn't used.
/// </summary>
public sealed partial class ReportViewModel : PageViewModel
{
    private readonly SessionService _sessions;

    public ReportViewModel(Shell shell) : base(shell)
    {
        _sessions = new SessionService(shell.Services.Paths);
    }

    public override string Title => "Customer report";
    public override string Subtitle => "A before-and-after PDF for the customer. Optional.";

    [ObservableProperty] private string _customerName = "";
    [ObservableProperty] private string _concerns = "";
    [ObservableProperty] private string? _concernsWarning;
    [ObservableProperty] private CustomerSession? _active;
    [ObservableProperty] private CustomerSession? _finished;
    [ObservableProperty] private bool _working;
    [ObservableProperty] private string _resultText = "";
    public ObservableCollection<ChangeRecord> ChangesSoFar { get; } = new();
    public ObservableCollection<PastReport> Past { get; } = new();

    public bool IsIdle => Active is null && Finished is null;
    public bool IsRunning => Active is not null;
    public bool IsDone => Finished is not null;
    public bool HasPast => Past.Count > 0;
    public bool HasChanges => ChangesSoFar.Count > 0;
    public string StartedText => Active is { } s
        ? $"Started {s.StartedAt.LocalDateTime:g}" + (s.Baseline is { } b ? $" · before: health {b.HealthScore}, {b.Findings} problem(s)" : "")
        : "";
    public string ChangesText => ChangesSoFar.Count == 0 ? "No changes yet. Use any page to fix things, then come back and click Finish."
        : $"{ChangesSoFar.Count} change(s) so far. They'll all be in the report.";

    partial void OnActiveChanged(CustomerSession? value) => NotifyState();
    partial void OnFinishedChanged(CustomerSession? value) => NotifyState();
    partial void OnConcernsChanged(string value) => ConcernsWarning = SensitiveTextDetector.Check(value);
    partial void OnCustomerNameChanged(string value) => ConcernsWarning = SensitiveTextDetector.Check(value) ?? SensitiveTextDetector.Check(Concerns);

    private void NotifyState()
    {
        OnPropertyChanged(nameof(IsIdle)); OnPropertyChanged(nameof(IsRunning)); OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(StartedText));
    }

    public override Task OnActivatedAsync()
    {
        // A report in progress survives restarts (e.g. reopening the app with admin rights).
        Active ??= _sessions.List().FirstOrDefault(s => !s.IsClosed);
        RefreshChanges();
        RefreshPast();
        return Task.CompletedTask;
    }

    private void RefreshChanges()
    {
        ChangesSoFar.Clear();
        if (Active is { } s)
            foreach (var c in ChangesSince(s)) ChangesSoFar.Add(c);
        OnPropertyChanged(nameof(HasChanges)); OnPropertyChanged(nameof(ChangesText));
    }

    /// <summary>Every change this app recorded after the report was started, oldest first.</summary>
    private List<ChangeRecord> ChangesSince(CustomerSession s) =>
        S.Journal.LoadAll().Where(c => c.CreatedAt >= s.StartedAt && c.Status != ChangeStatus.Pending).OrderBy(c => c.CreatedAt).ToList();

    private void RefreshPast()
    {
        Past.Clear();
        foreach (var s in _sessions.List().Where(s => s.IsClosed && s.ReportPath is not null).Take(20))
            Past.Add(new PastReport(s, this));
        OnPropertyChanged(nameof(HasPast));
    }

    [RelayCommand]
    private async Task Start()
    {
        if (Active is not null || Working) return;
        if (ConcernsWarning is { } warn) { Dialogs.Toast(warn, ToastKind.Warning); return; }
        Working = true;
        try
        {
            using (Dialogs.Busy("Checking the PC before you start…"))
            {
                var s = _sessions.Start("", CustomerName, "", "", Environment.MachineName);
                foreach (var line in Concerns.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
                    s.Concerns.Add(new CustomerConcern { Text = line });
                var before = await DiagnosticsViewModel.CollectAndAnalyzeAsync(Shell, ScanOptions(), new Progress<CollectionProgress>());
                s.Baseline = _sessions.SaveScan(s, before, "before");
                s.Advance(SessionStage.BaselineCaptured);
                s.Log($"Before scan: health {before.HealthScore}, {before.Findings.Count} finding(s).");
                _sessions.Save(s);
                Active = s;
                Finished = null;
            }
            RefreshChanges();
            Dialogs.Toast("Report started. Fix things anywhere in the app, then come back and click Finish.", ToastKind.Success);
        }
        catch (Exception ex) { S.Log($"Report start failed: {ex}"); Dialogs.Toast("Couldn't start the report: " + ex.Message, ToastKind.Warning); }
        finally { Working = false; }
    }

    [RelayCommand]
    private async Task Finish()
    {
        if (Active is not { } s || Working) return;
        Working = true;
        try
        {
            using (Dialogs.Busy("Checking the PC again and making the PDF…"))
            {
                var after = await DiagnosticsViewModel.CollectAndAnalyzeAsync(Shell, ScanOptions(), new Progress<CollectionProgress>());
                s.FollowUp = _sessions.SaveScan(s, after, "after");
                s.Advance(SessionStage.Rechecked);
                var changes = ChangesSince(s);
                var files = S.FileOps.LoadAll().Where(f => f.StartedAt >= s.StartedAt).ToList();
                s.Log($"After scan: health {after.HealthScore}, {after.Findings.Count} finding(s). {changes.Count} change(s) recorded.");
                var pdf = ReportBuilder.BuildSessionReport(new ReportInput
                {
                    Session = s,
                    Baseline = _sessions.LoadScan(s.Baseline),
                    FollowUp = after,
                    Changes = changes,
                    FileOperations = files,
                });
                var name = string.IsNullOrWhiteSpace(s.CustomerName) ? "" : "-" + SafeFileName(s.CustomerName);
                var path = Path.Combine(_sessions.SessionFolder(s), $"softreset-report{name}-{s.StartedAt:yyyyMMdd}.pdf");
                await File.WriteAllBytesAsync(path, pdf);
                s.ReportPath = path;
                s.Advance(SessionStage.ReportGenerated);
                _sessions.Close(s);
                var before = s.Baseline;
                ResultText = before is null
                    ? $"Health {after.HealthScore} · {changes.Count} change(s)"
                    : $"Health {before.HealthScore} → {after.HealthScore} · problems {before.Findings} → {after.Findings.Count} · {changes.Count} change(s)";
                Finished = s;
                Active = null;
            }
            RefreshChanges();
            RefreshPast();
        }
        catch (Exception ex) { S.Log($"Report finish failed: {ex}"); Dialogs.Toast("Couldn't finish the report: " + ex.Message, ToastKind.Warning); }
        finally { Working = false; }
    }

    [RelayCommand]
    private async Task Cancel()
    {
        if (Active is not { } s) return;
        if (!await Dialogs.ConfirmAsync("Cancel this report?", "The before scan is thrown away. Changes you made stay (undo them in Undo changes).", "Cancel report", "Keep going")) return;
        _sessions.Delete(s.Id);
        Active = null;
        RefreshChanges();
    }

    [RelayCommand]
    private void NewReport()
    {
        Finished = null;
        CustomerName = "";
        Concerns = "";
        ResultText = "";
    }

    [RelayCommand] private void OpenPdf() => Open(Finished?.ReportPath);
    [RelayCommand] private void OpenFolder() { if (Finished is { } s) S.Platform.Shell.Launch(new LaunchTarget(LaunchKind.Folder, _sessions.SessionFolder(s))); }
    [RelayCommand] private void RefreshProgress() => RefreshChanges();

    internal void Open(string? path)
    {
        if (path is null || !File.Exists(path)) { Dialogs.Toast("The PDF isn't there any more.", ToastKind.Warning); return; }
        var r = S.Platform.Shell.Launch(new LaunchTarget(LaunchKind.PdfDocument, path));
        if (!r.Success) Dialogs.Toast(r.Message, ToastKind.Warning);
        else if (S.DemoMode) Dialogs.Toast(r.Message);
    }

    internal async Task DeleteAsync(PastReport p)
    {
        if (!await Dialogs.ConfirmAsync("Delete this report?", "The PDF and its scans are deleted from this app's folder.", "Delete", danger: true)) return;
        _sessions.Delete(p.Session.Id);
        RefreshPast();
    }

    private CollectionOptions ScanOptions() => new()
    {
        CpuSampleDuration = TimeSpan.FromSeconds(Math.Clamp(S.Settings.ScanSampleSeconds, 1, 20)),
        IncludeConnectivityTests = S.Settings.IncludeConnectivityTests,
    };

    private static string SafeFileName(string s)
    {
        var clean = new string(s.Trim().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        return clean.Length > 40 ? clean[..40] : clean;
    }
}

public sealed partial class PastReport : ObservableObject
{
    private readonly ReportViewModel _owner;
    public PastReport(CustomerSession s, ReportViewModel owner) { Session = s; _owner = owner; }
    public CustomerSession Session { get; }
    public string Title => string.IsNullOrWhiteSpace(Session.CustomerName) ? "Report" : Session.CustomerName;
    public string Detail => $"{Session.StartedAt.LocalDateTime:g}" +
        (Session.Baseline is { } b && Session.FollowUp is { } a ? $" · health {b.HealthScore} → {a.HealthScore}" : "");
    [RelayCommand] private void Open() => _owner.Open(Session.ReportPath);
    [RelayCommand] private Task Delete() => _owner.DeleteAsync(this);
}
