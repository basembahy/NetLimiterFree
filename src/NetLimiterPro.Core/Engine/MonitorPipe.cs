using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Storage;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.Core.Engine;

public static class MonitorPipe
{
    public const string ServiceName = MonitorServiceRegistration.Name;
    private const int MaxMessageBytes = 64 * 1024 * 1024;

    public sealed record Request(string Action, JsonElement Data);
    public sealed record Reply(string? Error = null, RemoteStatus? Remote = null, MonitorStatus? Status = null);
    public sealed record RemoteStatus(bool IsRunning, string ListenUrl, string LastError);
    public sealed record MonitorStatus(string Version, SystemActivitySnapshot Snapshot, FullConfigBundle? Config,
        List<BlockerAskRequest> Asks, List<BlockerEvent> BlockerEvents, List<QuotaStatus> Quotas);
    public sealed record RuleTarget(string AppPath = "", string AppName = "", TrafficDirection Direction = TrafficDirection.Both,
        bool Enabled = true, long BytesPerSecond = 0, PriorityLevel Priority = PriorityLevel.Normal,
        BlockerAction BlockAction = BlockerAction.Deny, string RemoteIp = "", int? RemotePort = null,
        RuleType RuleType = RuleType.Limit);
    public sealed record RuleOrder(string Id, int Delta);
    public sealed record AskResponse(string Id, BlockerAskDecision Decision);

    public static NamedPipeServerStream CreateServer()
    {
        var security = new PipeSecurity();
        security.SetOwner(MonitorServiceRegistration.SystemSid);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(MonitorServiceRegistration.SystemSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(MonitorServiceRegistration.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    public static async Task<Reply> CallAsync(string action, object? payload, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var client = MonitorServiceRegistration.CreateClient();
        await client.ConnectAsync(350, timeout.Token).ConfigureAwait(false);
        MonitorServiceRegistration.VerifyServiceOwner(client);
        await WriteAsync(client, new Request(action, JsonSerializer.SerializeToElement(payload)), timeout.Token).ConfigureAwait(false);
        return await ReadAsync<Reply>(client, timeout.Token).ConfigureAwait(false);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxMessageBytes) throw new InvalidDataException("Invalid monitor message length.");
        var buffer = new byte[length];
        await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(buffer) ?? throw new InvalidDataException("Empty monitor message.");
    }

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken cancellationToken)
    {
        byte[] buffer = JsonSerializer.SerializeToUtf8Bytes(message);
        if (buffer.Length > MaxMessageBytes) throw new InvalidDataException("Monitor message is too large.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, buffer.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }
}
