using Avalonia.Controls;
using Mailbox.Core.Diagnostics;
using Tmds.DBus.Protocol;

namespace Mailbox.App;

/// <summary>What came of asking the desktop to print.</summary>
internal enum PortalPrintResult
{
    /// <summary>The reader chose a printer and the job was handed to it.</summary>
    Printed,

    /// <summary>The reader closed the print dialog without printing.</summary>
    Cancelled,

    /// <summary>No print portal answered on this desktop.</summary>
    Unavailable,

    /// <summary>The portal answered, and the job did not go through.</summary>
    Failed,
}

/// <summary>
/// Prints a PDF through the desktop's own print dialog: the XDG desktop portal's
/// <c>org.freedesktop.portal.Print</c>.
/// </summary>
/// <remarks>
/// <para>
/// This is the dialog the reference's Print opens on Windows, translated: the system's own list
/// of installed printers, with copies, pages and paper, and the job handed to the system's print
/// service. KDE's portal and GNOME's both implement it, and a sandboxed install reaches it the
/// same way an unsandboxed one does. Avalonia offers no print dialog and an off-screen Chromium
/// has none to show, so the page is laid out to PDF first and the PDF is what the portal prints.
/// </para>
/// <para>
/// Two calls, as the portal defines them: <c>PreparePrint</c> shows the dialog and answers with
/// the chosen settings and a token; <c>Print</c> sends the document with that token, so the job
/// goes where the reader just chose without a second dialog. Each answer arrives as a
/// <c>Response</c> signal on a request object whose path is known in advance from the
/// <c>handle_token</c>, so the watch is in place before the call goes out and an answer cannot
/// slip past it.
/// </para>
/// <para>
/// The settings the dialog answers with are kept for the rest of the session and offered back
/// next time, so the second message printed starts on the printer the first one went to.
/// </para>
/// </remarks>
internal static class PortalPrint
{
    private const string Service = "org.freedesktop.portal.Desktop";
    private const string ObjectPathOfPortal = "/org/freedesktop/portal/desktop";
    private const string Interface = "org.freedesktop.portal.Print";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DBusConnection? _connection;
    private static Dictionary<string, VariantValue>? _settings;
    private static Dictionary<string, VariantValue>? _pageSetup;

    /// <summary>
    /// The portal's window handle for <paramref name="owner"/>: <c>x11:&lt;XID&gt;</c> on X11, so
    /// the dialog is placed over the window that asked and kept above it. A native Wayland window
    /// would need an exported xdg-foreign handle, which Avalonia does not give out; an empty
    /// handle is what the portal specification says to send then, and the dialog opens unowned.
    /// </summary>
    internal static string ParentOf(TopLevel? owner)
        => owner?.TryGetPlatformHandle() is { HandleDescriptor: "XID", Handle: var xid } && xid != 0
            ? $"x11:{xid.ToInt64():x}"
            : string.Empty;

    /// <summary>
    /// Shows the desktop's print dialog for <paramref name="pdfPath"/> and prints it to the
    /// printer the reader chooses.
    /// </summary>
    internal static async Task<PortalPrintResult> PrintAsync(TopLevel? owner, string title, string pdfPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(pdfPath);

        // A posed run never reaches the desktop it is running on: the harness reads this line
        // instead, the way DesktopOpen does for every other hand-over.
        if (Mailbox.Core.Platform.DesktopOpen.IsPosedRun
            && Environment.GetEnvironmentVariable("MAILBOX_PRINT_PORTAL") is not { Length: > 0 })
        {
            Log.Info($"Harness: would have shown the print dialog for {pdfPath} ({new FileInfo(pdfPath).Length} bytes).");
            return PortalPrintResult.Printed;
        }

        var parent = ParentOf(owner);

        // One print at a time: the second would race the first for the remembered settings, and
        // two print dialogs from one press is never what was meant.
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            DBusConnection connection;
            try
            {
                connection = await ConnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"The print portal could not be reached: {ex.Message}");
                return PortalPrintResult.Unavailable;
            }

            Dictionary<string, VariantValue> prepared;
            try
            {
                var (code, results) = await RequestAsync(connection, "PreparePrint", token =>
                {
                    var writer = connection.GetMessageWriter();
                    writer.WriteMethodCallHeader(Service, ObjectPathOfPortal, Interface, "PreparePrint", "ssa{sv}a{sv}a{sv}");
                    writer.WriteString(parent);
                    writer.WriteString(title);
                    writer.WriteDictionary(_settings ?? []);
                    writer.WriteDictionary(_pageSetup ?? []);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>
                    {
                        ["handle_token"] = VariantValue.String(token),
                        ["modal"] = VariantValue.Bool(true),
                    });
                    return writer.CreateMessage();
                }).ConfigureAwait(false);

                if (code == 1)
                {
                    Log.Info("Print: the dialog was closed without printing.");
                    return PortalPrintResult.Cancelled;
                }

                if (code != 0)
                {
                    Log.Warn($"Print: the portal refused the dialog (response {code}).");
                    return PortalPrintResult.Failed;
                }

                prepared = results;
            }
            catch (DBusErrorReplyException ex) when (ex.ErrorName is "org.freedesktop.DBus.Error.ServiceUnknown"
                                               or "org.freedesktop.DBus.Error.UnknownMethod"
                                               or "org.freedesktop.DBus.Error.UnknownInterface"
                                               or "org.freedesktop.DBus.Error.UnknownObject")
            {
                Log.Warn($"Print: this desktop has no print portal ({ex.ErrorName}).");
                return PortalPrintResult.Unavailable;
            }

            if (prepared.TryGetValue("settings", out var settings)) _settings = settings.GetDictionary<string, VariantValue>();
            if (prepared.TryGetValue("page-setup", out var pageSetup)) _pageSetup = pageSetup.GetDictionary<string, VariantValue>();
            if (!prepared.TryGetValue("token", out var tokenValue))
            {
                Log.Warn("Print: the portal answered the dialog without a token.");
                return PortalPrintResult.Failed;
            }

            var printToken = tokenValue.GetUInt32();
            var printer = _settings is { } chosen && chosen.TryGetValue("printer", out var name) ? name.GetString() : "(not named)";

            using var document = File.OpenHandle(pdfPath, FileMode.Open, FileAccess.Read);
            var (printed, _) = await RequestAsync(connection, "Print", token =>
            {
                var writer = connection.GetMessageWriter();
                writer.WriteMethodCallHeader(Service, ObjectPathOfPortal, Interface, "Print", "ssha{sv}");
                writer.WriteString(parent);
                writer.WriteString(title);
                writer.WriteHandle(document);
                writer.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["handle_token"] = VariantValue.String(token),
                    ["modal"] = VariantValue.Bool(true),
                    ["token"] = VariantValue.UInt32(printToken),
                });
                return writer.CreateMessage();
            }).ConfigureAwait(false);

            if (printed == 0)
            {
                Log.Info($"Print: “{title}” sent to {printer}.");
                return PortalPrintResult.Printed;
            }

            if (printed == 1) return PortalPrintResult.Cancelled;

            Log.Warn($"Print: the portal did not print “{title}” (response {printed}).");
            return PortalPrintResult.Failed;
        }
        catch (Exception ex)
        {
            Log.Warn("Print: the print portal failed.", ex);
            return PortalPrintResult.Failed;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Prints through the portal, and on a desktop without one opens the PDF in the desktop's
    /// viewer instead, whose own Print reaches the same printers. Says nothing on a cancel.
    /// </summary>
    internal static async Task PrintOrOpenAsync(TopLevel? owner, string title, string pdfPath)
    {
        if (await PrintAsync(owner, title, pdfPath).ConfigureAwait(false) == PortalPrintResult.Unavailable)
        {
            Log.Info("Print: no print portal, so the PDF goes to the desktop's viewer.");
            Mailbox.Core.Platform.DesktopOpen.Open(pdfPath);
        }
    }

    private static async Task<DBusConnection> ConnectAsync()
    {
        if (_connection is { } open) return open;

        var address = DBusAddress.Session ?? throw new InvalidOperationException("there is no session bus");
        var connection = new DBusConnection(address);
        await connection.ConnectAsync().ConfigureAwait(false);
        _connection = connection;
        return connection;
    }

    /// <summary>
    /// One portal request: watches the request object the call will create, makes the call, and
    /// waits for its <c>Response</c>. Answers the response code (0 done, 1 cancelled, 2 other)
    /// and the results.
    /// </summary>
    private static async Task<(uint Code, Dictionary<string, VariantValue> Results)> RequestAsync(
        DBusConnection connection, string method, Func<string, MessageBuffer> build)
    {
        var token = "mailbox" + Guid.NewGuid().ToString("N");
        var sender = (connection.UniqueName ?? string.Empty).TrimStart(':').Replace('.', '_');
        var path = $"/org/freedesktop/portal/desktop/request/{sender}/{token}";

        var answer = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        using var watch = await WatchResponseAsync(connection, path, answer).ConfigureAwait(false);

        var handle = await connection.CallMethodAsync(
            build(token),
            static (Message message, object? _) => message.GetBodyReader().ReadObjectPathAsString(),
            null).ConfigureAwait(false);

        // An older portal names the request itself; the answer then comes on that path.
        using var late = string.Equals(handle, path, StringComparison.Ordinal)
            ? null
            : await WatchResponseAsync(connection, handle, answer).ConfigureAwait(false);
        if (late is not null) Log.Info($"Print: the portal's {method} request is {handle}, not the expected path.");

        return await answer.Task.ConfigureAwait(false);
    }

    private static ValueTask<IDisposable> WatchResponseAsync(
        DBusConnection connection, string path,
        TaskCompletionSource<(uint, Dictionary<string, VariantValue>)> answer)
        => connection.WatchSignalAsync(
            // No sender: the signal arrives from the portal's unique name, and the client-side
            // filter compares that against this string as written — the well-known name never
            // matched, and every answer the portal sent was dropped. The path alone is ours.
            null, path, "org.freedesktop.portal.Request", "Response",
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                return (reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue());
            },
            (Notification<(uint, Dictionary<string, VariantValue>)> note) =>
            {
                // Value first: asking a value notification for its Exception throws, and a
                // handler that throws makes the library close the connection, so the answer
                // is never seen.
                if (note.HasValue) answer.TrySetResult(note.Value);
                else answer.TrySetException(note.Exception ?? new InvalidOperationException("the portal request ended without an answer"));
            },
            ObserverFlags.None,
            false,
            null);
}
