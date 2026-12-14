using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace PixelForge.Presentation.Services;

public static class ShellActivationService
{
    private const int MaxMessageChars = 128 * 1024;
    private static readonly string PipeName = BuildPipeName();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static string BuildPipeName()
    {
        string user;
        try { user = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName; }
        catch { user = Environment.UserName; }
        // PRE-18: session-qualify the pipe name to align with the Local\
        // (per-logon-session) single-instance mutex scope in App.xaml.cs.
        // Two instances in different sessions can then never collide on one
        // machine-wide pipe while both believing they are primary.
        var sessionId = 0;
        try { sessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId; }
        catch { }
        return $"PixelForge.Activation.v1.s{sessionId}." + user.Replace('\\', '_');
    }

    private static PipeSecurity CreatePipeSecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException(
            "The current Windows user SID is unavailable; shell activation is disabled.");
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    public static void StartServer(Action<string[]> onActivated, Action<string>? log = null)
    {
        _ = Task.Run(async () =>
        {
            var consecutiveFailures = 0;
            while (true)
            {
                try
                {
                    using var server = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, CreatePipeSecurity());
                    await server.WaitForConnectionAsync();
                    using var reader = new StreamReader(server, Encoding.UTF8, false, 8192, leaveOpen: true);
                    var builder = new StringBuilder();
                    var buffer = new char[8192];
                    int read;
                    // PRE-18: a stalled same-user client must not block the
                    // single-instance server forever; bound each read.
                    using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    while ((read = await reader.ReadAsync(buffer.AsMemory(), readTimeout.Token).AsTask().ConfigureAwait(false)) > 0)
                    {
                        builder.Append(buffer, 0, read);
                        if (builder.Length > MaxMessageChars)
                            throw new InvalidDataException("The activation request is too large.");
                    }
                    var args = JsonSerializer.Deserialize<string[]>(builder.ToString(), JsonOptions);
                    if (args is { Length: <= 256 } &&
                        args.All(arg => !string.IsNullOrWhiteSpace(arg) &&
                                        arg.Length <= 32768 &&
                                        !arg.Any(char.IsControl)))
                    {
                        onActivated(args);
                    }
                    consecutiveFailures = 0;
                }
                catch (Exception ex)
                {
                    consecutiveFailures++;
                    // PRE-18: logged, bounded exponential backoff instead of
                    // a silent fixed 250 ms spin.
                    var delayMs = (int)Math.Min(5000, 250 * Math.Pow(2, Math.Min(consecutiveFailures - 1, 4)));
                    var message = $"Shell activation pipe error (attempt {consecutiveFailures}, retry in {delayMs} ms): {ex.Message}";
                    try { log?.Invoke(message); } catch { }
                    System.Diagnostics.Debug.WriteLine(message);
                    await Task.Delay(delayMs);
                }
            }
        });
    }

    public static async Task SendToRunningInstanceAsync(string[] args)
    {
        // PRE-02: even a bare relaunch (no args) must reach the running
        // instance so it can raise its window; an empty activation is a
        // valid "just activate" message.
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                await using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out,
                    PipeOptions.Asynchronous);
                await client.ConnectAsync(250);
                await using var writer = new StreamWriter(client);
                await writer.WriteAsync(JsonSerializer.Serialize(args));
                await writer.FlushAsync();
                return;
            }
            catch
            {
                if (attempt < 7) await Task.Delay(150);
            }
        }
    }
}
