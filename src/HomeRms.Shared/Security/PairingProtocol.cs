using Grpc.Core;

namespace HomeRms.Shared.Security;

/// <summary>
/// Wire contract for on-device pairing prompts. A first connection to an unpaired agent blocks
/// GetAgentInfo until the person at that computer answers the prompt, so only an explicit,
/// long-deadline connect may trigger it; probes must say so and get <see cref="NotPaired"/> back.
/// </summary>
public static class PairingProtocol
{
    /// <summary>Request header marking a background reachability probe (never opens a prompt).</summary>
    public const string ProbeHeader = "x-homerms-probe";

    /// <summary>FailedPrecondition detail: the agent is online but this controller is not paired yet.</summary>
    public const string NotPaired = "NOT_PAIRED";

    /// <summary>Calls with less time left than this are not allowed to open a pairing prompt.</summary>
    public static readonly TimeSpan MinPromptDeadline = TimeSpan.FromSeconds(20);

    /// <summary>Deadline the controller uses while the person at the agent decides (prompt auto-denies at 60 s).</summary>
    public static readonly TimeSpan PromptWait = TimeSpan.FromSeconds(75);

    public static Metadata ProbeHeaders() => new() { { ProbeHeader, "1" } };

    public static bool IsNotPaired(Exception ex) =>
        ex is RpcException { StatusCode: StatusCode.FailedPrecondition } r && r.Status.Detail == NotPaired;
}
