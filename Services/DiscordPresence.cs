using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
namespace Nexus;

public static class DiscordConfig
{
    /// <summary>Application ID from the Discord Developer Portal (see DISCORD.md). It is public, not a secret.</summary>
    const string BuiltInApplicationId = "1587753520805847042";

    public const string LargeImage = "nexus_logo";

    public static string ApplicationId =>
        Environment.GetEnvironmentVariable("NEXUS_DISCORD_APP_ID") is { Length: > 0 } id ? id.Trim() : BuiltInApplicationId;
}

public enum PresenceStatus { Off, NotConfigured, Waiting, Connected, Rejected }

/// <summary>
/// Discord Rich Presence over Discord's local IPC (RPC). Everything runs on a background task;
/// no call here blocks the caller or throws because Discord is missing, closed or misbehaving.
/// </summary>
public sealed class DiscordPresence
{
    const int Handshake = 0, Frame = 1, Close = 2, Ping = 3, Pong = 4;
    const int MaxFrame = 64 * 1024;

    readonly string applicationId;
    readonly Func<CancellationToken, Task<Stream?>> connect;
    readonly TimeSpan minInterval, retryFirst, retryMax;
    readonly long started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    readonly object gate = new();
    readonly CancellationTokenSource stop = new();

    TaskCompletionSource wake = New();
    PresenceCard? wanted;
    bool enabled, urgent, stopping;
    Task? loop;

    public PresenceStatus Status { get; private set; } = PresenceStatus.Off;
    public string Error { get; private set; } = "";

    public DiscordPresence(string applicationId, Func<CancellationToken, Task<Stream?>>? connect = null,
        TimeSpan? minInterval = null, TimeSpan? retryFirst = null, TimeSpan? retryMax = null)
    {
        this.applicationId = applicationId;
        this.connect = connect ?? OpenDiscord;
        // Discord limits how often a status may change, so quick tab switching is merged into one update.
        this.minInterval = minInterval ?? TimeSpan.FromSeconds(4);
        this.retryFirst = retryFirst ?? TimeSpan.FromSeconds(3);
        this.retryMax = retryMax ?? TimeSpan.FromSeconds(30);
    }

    static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The whole desired state. Cheap and safe to call repeatedly with the same values.</summary>
    /// <param name="immediately">Skips the rate limit: used when the user has just restricted what is shared.</param>
    public void Update(bool on, PresenceCard? card, bool immediately = false)
    {
        lock (gate)
        {
            if (stopping || (on == enabled && card == wanted)) return;
            urgent |= immediately && card != wanted;
            enabled = on;
            wanted = card;
            if (on && applicationId.Length == 0) Status = PresenceStatus.NotConfigured;
            else if (!on && loop == null) Status = PresenceStatus.Off;
            // Nothing is started, and Discord is not contacted, until the user turns the feature on.
            if (on && applicationId.Length > 0) loop ??= Task.Run(RunAsync);
            wake.TrySetResult();
        }
    }

    /// <summary>Clears the status and disconnects. Gives up after a moment so that closing never hangs.</summary>
    public async Task StopAsync()
    {
        Task? running;
        lock (gate) { stopping = true; running = loop; wake.TrySetResult(); }
        if (running == null) return;
        if (await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(1.5))).ConfigureAwait(false) != running)
        {
            stop.Cancel();
            await Task.WhenAny(running, Task.Delay(500)).ConfigureAwait(false);
        }
    }

    (bool On, PresenceCard? Card, bool Urgent, bool Stopping, Task Wake) Snapshot()
    {
        lock (gate)
        {
            if (wake.Task.IsCompleted) wake = New();
            return (enabled, wanted, urgent, stopping, wake.Task);
        }
    }

    async Task RunAsync()
    {
        var retry = retryFirst;
        while (true)
        {
            var now = Snapshot();
            if (now.Stopping) break;
            if (!now.On)
            {
                Status = PresenceStatus.Off;
                await now.Wake.ConfigureAwait(false);
                continue;
            }

            var pause = retry;
            try
            {
                if (Status != PresenceStatus.Rejected) Status = PresenceStatus.Waiting;
                using var stream = await connect(stop.Token).ConfigureAwait(false);
                if (stream == null) Status = PresenceStatus.Waiting;
                else if (await SessionAsync(stream).ConfigureAwait(false))
                    retry = pause = retryFirst; // it worked: come back quickly after a Discord restart
                else if (Status == PresenceStatus.Rejected)
                    pause = retryMax; // Discord refused the application: asking often will not help
            }
            catch (Exception x) { Error = x.Message; } // presence is optional: nothing here may reach the application

            now = Snapshot();
            if (now.Stopping) break;
            if (now.On && Status != PresenceStatus.Rejected) Status = PresenceStatus.Waiting;
            // A status change does not shorten the wait; turning off or closing does.
            var until = DateTime.UtcNow + pause;
            while (!now.Stopping && now.On && DateTime.UtcNow < until)
            {
                await Task.WhenAny(now.Wake, Delay(until - DateTime.UtcNow)).ConfigureAwait(false);
                now = Snapshot();
            }
            retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, retryMax.Ticks));
        }
        Status = PresenceStatus.Off;
    }

    Task Delay(TimeSpan time) => Task.Delay(time > TimeSpan.Zero ? time : TimeSpan.Zero, stop.Token);

    /// <summary>One connection. True if Discord had accepted the handshake.</summary>
    async Task<bool> SessionAsync(Stream stream)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        Task<(int Op, string Json)>? read = null;
        var ready = false;
        try
        {
            await WriteAsync(stream, Handshake, JsonSerializer.Serialize(new { v = 1, client_id = applicationId })).ConfigureAwait(false);
            var hello = await ReadAsync(stream, session.Token).WaitAsync(TimeSpan.FromSeconds(10), stop.Token).ConfigureAwait(false);
            if (hello.Op != Frame || Field(hello.Json, "evt") != "READY")
            {
                Error = Field(hello.Json, "message") ?? "Handshake refused";
                Status = PresenceStatus.Rejected;
                return false;
            }
            ready = true;
            Status = PresenceStatus.Connected;
            Error = "";

            PresenceCard? shown = null;
            var sentAt = DateTime.MinValue;
            read = ReadAsync(stream, session.Token);
            while (true)
            {
                var now = Snapshot();
                if (now.Stopping || !now.On)
                {
                    if (shown != null) await SendAsync(stream, null).ConfigureAwait(false);
                    return true;
                }

                var wait = TimeSpan.FromSeconds(30);
                if (now.Card != shown)
                {
                    var left = sentAt + minInterval - DateTime.UtcNow;
                    // Removing information is never delayed.
                    if (left <= TimeSpan.Zero || now.Urgent || now.Card == null)
                    {
                        await SendAsync(stream, now.Card).ConfigureAwait(false);
                        shown = now.Card;
                        sentAt = DateTime.UtcNow;
                        lock (gate) if (wanted == now.Card) urgent = false;
                    }
                    else wait = left;
                }

                using var timer = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                var first = await Task.WhenAny(read, now.Wake, Task.Delay(wait, timer.Token)).ConfigureAwait(false);
                timer.Cancel();
                if (first != read) continue;

                var (op, json) = await read.ConfigureAwait(false);
                if (op == Close) { Error = Field(json, "message") ?? ""; return true; }
                if (op == Ping) await WriteAsync(stream, Pong, json).ConfigureAwait(false);
                else if (op == Frame && Field(json, "evt") == "ERROR") Error = Field(json, "message") ?? "Discord error";
                read = ReadAsync(stream, session.Token);
            }
        }
        catch (Exception x) when (x is IOException or SocketException or ObjectDisposedException or OperationCanceledException or TimeoutException or InvalidDataException or JsonException)
        {
            Error = x.Message;
            return ready;
        }
        finally
        {
            session.Cancel();
            // An abandoned read must be observed: NEXUS treats unobserved task exceptions as a crash.
            _ = read?.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    Task SendAsync(Stream stream, PresenceCard? card)
    {
        object? activity = card == null ? null : new
        {
            details = card.Details,
            state = card.State,
            timestamps = new { start = started },
            assets = new
            {
                large_image = DiscordConfig.LargeImage, large_text = "NEXUS Git Manager",
                small_image = card.SmallImage, small_text = card.Details
            }
        };
        var payload = new { cmd = "SET_ACTIVITY", args = new { pid = Environment.ProcessId, activity }, nonce = Guid.NewGuid().ToString() };
        // "state": null is not accepted as an activity field, so empty fields are left out.
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = card == null ? System.Text.Json.Serialization.JsonIgnoreCondition.Never
                : System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
        return WriteAsync(stream, Frame, json);
    }

    async Task WriteAsync(Stream stream, int op, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var frame = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, op);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), body.Length);
        body.CopyTo(frame, 8);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        await stream.WriteAsync(frame, limit.Token).ConfigureAwait(false);
        await stream.FlushAsync(limit.Token).ConfigureAwait(false);
    }

    static async Task<(int Op, string Json)> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (length is < 0 or > MaxFrame) throw new InvalidDataException("Bad frame length");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return (BinaryPrimitives.ReadInt32LittleEndian(header), Encoding.UTF8.GetString(body));
    }

    /// <summary>"message" may be at the top level (CLOSE) or inside "data" (ERROR).</summary>
    static string? Field(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString();
            return root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
                && d.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The first running Discord Desktop (stable, PTB or Canary take the next free number).</summary>
    static async Task<Stream?> OpenDiscord(CancellationToken ct)
    {
        for (var i = 0; i < 10; i++)
        {
            if (!OperatingSystem.IsWindows()) return null; // NEXUS is a Windows application
            var pipe = new NamedPipeClientStream(".", "discord-ipc-" + i, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(50, ct).ConfigureAwait(false);
                return pipe;
            }
            catch (Exception x) when (x is TimeoutException or IOException or UnauthorizedAccessException) { pipe.Dispose(); }
        }
        return null;
    }
}
