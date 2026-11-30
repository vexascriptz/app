using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using SoftReset.App.ViewModels;
using SoftReset.Core.Safety;

namespace SoftReset.App.Tests;

/// <summary>The optional before/after customer report.</summary>
public class CustomerReportTests
{
    [AvaloniaFact]
    public async Task Start_fix_something_finish_and_the_pdf_lists_the_change()
    {
        using var h = new UiHarness();
        await h.NavigateAsync(h.Vm.Report);
        h.Type(h.Find<TextBox>("CustomerNameBox"), "Sam Lee");
        h.Type(h.Find<TextBox>("ConcernsBox"), "Slow to start\nGames stutter");
        h.Click(h.Find<Button>("StartReportButton"));
        await h.WaitAsync(() => h.Vm.Report.IsRunning && !h.Vm.Report.Working, 30_000);
        var session = h.Vm.Report.Active!;
        Assert.Equal(2, session.Concerns.Count);
        Assert.NotNull(session.Baseline);
        Assert.True(File.Exists(session.Baseline!.File));
        h.Screenshot("18-report-running");

        // Fix something somewhere else in the app.
        await h.NavigateAsync(h.Vm.Dashboard);
        _ = h.Vm.Dashboard.CheckNowAsync();
        await h.WaitAsync(() => h.Vm.Dashboard.HasCheckup && !h.Vm.Dashboard.IsChecking, 30_000);
        h.Vm.Dashboard.Checkup.SelectMany(g => g.Items).Single(r => r.Name == "Power plan").FixCommand.Execute(null);
        await h.WaitAsync(() => h.Vm.CurrentDialog is AutoPlanDialogViewModel, 30_000);
        h.Click(h.Find<Button>("AutoOptimizeConfirmButton"));
        await h.WaitAsync(() => h.Vm.CurrentDialog is AutoResultDialogViewModel, 30_000);
        h.Click(h.Find<Button>("AutoOkButton"));
        await h.WaitAsync(() => h.Vm.CurrentDialog is null && !h.Vm.Dashboard.IsChecking, 30_000);

        // Back on the report page the change is listed, and Finish makes the PDF.
        await h.NavigateAsync(h.Vm.Report);
        await h.WaitAsync(() => h.Vm.Report.ChangesSoFar.Count > 0);
        Assert.Contains(h.Vm.Report.ChangesSoFar, c => c.Status is ChangeStatus.Verified or ChangeStatus.Applied);
        h.Click(h.Find<Button>("FinishReportButton"));
        await h.WaitAsync(() => h.Vm.Report.IsDone && !h.Vm.Report.Working, 30_000);
        h.Screenshot("19-report-done");

        var done = h.Vm.Report.Finished!;
        Assert.True(done.IsClosed);
        Assert.NotNull(done.FollowUp);
        Assert.Contains("→", h.Vm.Report.ResultText);
        var pdf = File.ReadAllBytes(done.ReportPath!);
        Assert.True(pdf.Length > 2_000);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Contains("Sam-Lee", Path.GetFileName(done.ReportPath));
        File.Copy(done.ReportPath!, Path.Combine(UiHarness.ScreenshotDir, "sample-customer-report.pdf"), overwrite: true);
        Assert.Single(h.Vm.Report.Past);

        h.Click(h.Find<Button>("OpenPdfButton"));
        Assert.Contains(h.Platform.LaunchedTargets, t => t.Kind == Core.Platform.LaunchKind.PdfDocument && t.Target == done.ReportPath);

        h.Click(h.Find<Button>("NewReportButton"));
        Assert.True(h.Vm.Report.IsIdle);
    }

    [AvaloniaFact]
    public async Task Passwords_in_the_concerns_are_flagged_and_the_report_does_not_start()
    {
        using var h = new UiHarness();
        await h.NavigateAsync(h.Vm.Report);
        h.Type(h.Find<TextBox>("ConcernsBox"), "Can't log in, password: hunter2");
        Assert.NotNull(h.Vm.Report.ConcernsWarning);
        h.Click(h.Find<Button>("StartReportButton"));
        h.Pump(30);
        Assert.False(h.Vm.Report.IsRunning);
    }

    [AvaloniaFact]
    public async Task Cancel_throws_the_report_away()
    {
        using var h = new UiHarness();
        await h.NavigateAsync(h.Vm.Report);
        h.Click(h.Find<Button>("StartReportButton"));
        await h.WaitAsync(() => h.Vm.Report.IsRunning && !h.Vm.Report.Working, 30_000);
        var folder = Path.Combine(h.Services.Paths.Sessions, h.Vm.Report.Active!.Id);
        Assert.True(Directory.Exists(folder));
        _ = h.Vm.Report.CancelCommand.ExecuteAsync(null);
        await h.AnswerDialogAsync<ConfirmDialogViewModel>("ConfirmButton");
        await h.WaitAsync(() => h.Vm.Report.IsIdle);
        Assert.False(Directory.Exists(folder));
    }
}
