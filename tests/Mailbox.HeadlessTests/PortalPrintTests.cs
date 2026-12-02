using Mailbox.App;

namespace Mailbox.HeadlessTests;

/// <summary>
/// The print portal exchange, run against a stand-in portal on a private bus.
/// </summary>
/// <remarks>
/// Only when <c>MAILBOX_PORTAL_FAKE</c> names the stand-in's log: the stand-in answers as a
/// person pressing Print or Cancel would and logs what the second call delivered, and no other
/// bus may be used for this — the real portal would show a dialog and print on paper.
/// <c>scratch/printfix/portal-test.sh</c> starts the bus and the stand-in and runs these.
/// </remarks>
public class PortalPrintTests
{
    private static string? FakeLog => Environment.GetEnvironmentVariable("MAILBOX_PORTAL_FAKE");

    [Fact]
    public async Task Print_goes_through_the_dialog_and_hands_the_document_over()
    {
        Assert.SkipWhen(FakeLog is null || Environment.GetEnvironmentVariable("FAKE_PORTAL") == "cancel",
            "No stand-in print portal on this bus.");
        Environment.SetEnvironmentVariable("MAILBOX_PRINT_PORTAL", "1");

        var pdf = Path.Combine(Path.GetTempPath(), $"portal-test-{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(pdf, "%PDF-1.4\n% a test document\n"u8.ToArray(), TestContext.Current.CancellationToken);
        try
        {
            var result = await PortalPrint.PrintAsync(null, "Portal test", pdf).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            Assert.Equal(PortalPrintResult.Printed, result);
            var log = await File.ReadAllTextAsync(FakeLog!, TestContext.Current.CancellationToken);
            Assert.Contains("PreparePrint parent='' title='Portal test'", log);
            Assert.Contains("Print title='Portal test' bytes=27 pdf=True token_ok=True", log);
        }
        finally
        {
            File.Delete(pdf);
        }
    }

    [Fact]
    public async Task A_closed_dialog_prints_nothing()
    {
        Assert.SkipWhen(FakeLog is null || Environment.GetEnvironmentVariable("FAKE_PORTAL") != "cancel",
            "No cancelling stand-in print portal on this bus.");
        Environment.SetEnvironmentVariable("MAILBOX_PRINT_PORTAL", "1");

        var pdf = Path.Combine(Path.GetTempPath(), $"portal-test-{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(pdf, "%PDF-1.4\n"u8.ToArray(), TestContext.Current.CancellationToken);
        try
        {
            Assert.Equal(PortalPrintResult.Cancelled, await PortalPrint.PrintAsync(null, "Cancelled", pdf).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.DoesNotContain("Print title='Cancelled'", await File.ReadAllTextAsync(FakeLog!, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(pdf);
        }
    }
}
