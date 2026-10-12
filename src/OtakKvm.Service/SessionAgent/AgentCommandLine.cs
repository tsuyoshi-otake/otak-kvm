namespace OtakKvm.Service.SessionAgent;

/// <summary>
/// The arguments the installed Service passes when it starts its session
/// agent: the name of the event that asks the agent to stop gracefully and
/// the launcher's process id, whose exit also stops the agent so a crashed
/// launcher never leaves an orphan holding the ports.
/// </summary>
/// <remarks>
/// Both arguments use <c>--key=value</c> form and are removed from the
/// argument list before it reaches the host builder, so the configuration
/// command-line provider never sees them.
/// </remarks>
public sealed record AgentCommandLine(string StopEventName, int ParentProcessId)
{
    public const string StopEventPrefix = "--agent-stop-event=";
    public const string ParentPrefix = "--agent-parent=";

    public IReadOnlyList<string> ToArguments() =>
        [StopEventPrefix + StopEventName, ParentPrefix + ParentProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)];

    /// <summary>
    /// Splits <paramref name="args"/> into the agent arguments (null when
    /// neither is present: not an agent) and everything else.
    /// </summary>
    /// <exception cref="ArgumentException">Only one of the two is present, or a value is malformed.</exception>
    public static AgentCommandLine? Extract(IReadOnlyList<string> args, out string[] rest)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? stopEvent = null;
        string? parent = null;
        var remaining = new List<string>(args.Count);
        foreach (var arg in args)
        {
            if (arg.StartsWith(StopEventPrefix, StringComparison.Ordinal))
            {
                stopEvent = arg[StopEventPrefix.Length..];
            }
            else if (arg.StartsWith(ParentPrefix, StringComparison.Ordinal))
            {
                parent = arg[ParentPrefix.Length..];
            }
            else
            {
                remaining.Add(arg);
            }
        }

        rest = [.. remaining];
        if (stopEvent is null && parent is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(stopEvent))
        {
            throw new ArgumentException("Agent mode needs a non-empty " + StopEventPrefix + "<name>.", nameof(args));
        }

        if (!int.TryParse(parent, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid)
            || pid <= 0)
        {
            throw new ArgumentException("Agent mode needs a positive " + ParentPrefix + "<pid>.", nameof(args));
        }

        return new AgentCommandLine(stopEvent, pid);
    }
}
