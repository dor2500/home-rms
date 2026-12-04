namespace HomeRms.Agent.Core;

/// <summary>
/// Local, per-user switches the person at this PC sets in the agent window. Stored as marker files in
/// %LocalAppData%\HomeRMS so a remote Controller can never change them. Every switch only ever makes the
/// agent stricter than its default.
/// </summary>
public static class AgentPreferences
{
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeRMS");

    private static string ViewOnlyFlag => Path.Combine(Dir, "agent-view-only.flag");

    private static volatile int _viewOnly = -1; // -1 = not read yet

    /// <summary>
    /// When false the agent is view only: an approved Controller may watch the screen but every mouse /
    /// keyboard event is refused. Default true (the behaviour of earlier versions).
    /// </summary>
    public static bool RemoteControlAllowed
    {
        get
        {
            if (_viewOnly < 0) _viewOnly = File.Exists(ViewOnlyFlag) ? 1 : 0;
            return _viewOnly == 0;
        }
        set
        {
            try
            {
                if (value) { if (File.Exists(ViewOnlyFlag)) File.Delete(ViewOnlyFlag); }
                else
                {
                    Directory.CreateDirectory(Dir);
                    File.WriteAllText(ViewOnlyFlag, "1");
                }
            }
            catch { /* the in-memory switch below still applies for this run */ }
            _viewOnly = value ? 0 : 1;
            Changed?.Invoke();
        }
    }

    /// <summary>Raised after a switch changed (the UI refreshes its toggles and the session panel).</summary>
    public static event Action? Changed;
}
