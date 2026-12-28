// AgentOs.Web/Services/AppCatalog.cs
// Single source of truth for the desktop's launchable apps. The Start menu, dock and
// desktop icons all read from here so a new app is registered in exactly one place.

using System.Collections.Generic;
using System.Linq;
using AgentOs.SharedKernel.Identity;
using AgentOs.Web.Components.Pages;
using AgentOs.Web.Shell.Services;

namespace AgentOs.Web.Services;

/// <summary>The catalog of apps the AgentOS.NET shell can launch — built-ins plus any registered by plugins.</summary>
public static class AppCatalog
{
    // Four apps are Pinned (the GNOME Dash) — the MVP loop (docs/plans/mvp.md): Home · Board · Insights · Settings. The
    // Workflow studio (the 5-agent pipeline as a graph) is outside the MVP and stays one Activities / Ctrl+K search away. Terminal and Files are tabs of
    // Board (Log, Files) and stay launchable on their own from Activities. Everything else is unpinned — still launchable via Activities search / deep
    // links, and the admin/system surfaces are collected behind the Settings hub. Pinned defaults to
    // true on the DesktopApp record, so unpinned apps MUST say Pinned: false explicitly.
    private static readonly List<DesktopApp> _builtIn = new()
    {
        // Insights is the landing dashboard (runs · agent utilisation · cost analytics + budget); running
        // the pipeline lives in the Workflow app, so there is no separate "Agents" run window. The old
        // standalone Overview + Cost admin windows are folded in here.
        // Home is the task-first landing (UX phase 2): describe a change → Run now; recent runs; setup checklist.
        new("home",     "Home",     "house", "Describe a change and run the agents — recent runs and setup", "Agents", 1000, 760, Pinned: true, ComponentType: typeof(HomeApp), Color: "#3584e4"),
        new("workflow", "Workflow", "graph", "Build & run the agent pipeline as a visual graph", "Agents", 1320, 840, Pinned: false, ComponentType: typeof(OrchestrationStudio), Color: "#9141ac"),
        new("board",    "Board",    "git-pull-request", "Boards → tickets → AI sessions → PRs", "Agents", 1000, 660, Pinned: true, ComponentType: typeof(BoardApp), Color: "#2ec27e"),
        new("insights", "Insights", "chart", "Runs, agent utilisation and LLM cost — analytics + budget", "Agents", 1180, 760, Pinned: true, ComponentType: typeof(InsightsApp), Color: "#1c71d8"),
        new("settings", "Settings", "gear",  "Model keys, agents, governance, people and personal preferences",   "System", 1060, 700, Pinned: true, ComponentType: typeof(SettingsHub), Color: "#5e5c64"),
        new("terminal", "Terminal", "terminal", "Live read-only tail of the runner's session feed", "Agents", 780, 520, Pinned: false, ComponentType: typeof(TerminalApp), Color: "#2b2b2e"),
        new("files",    "Files",    "folder", "Browse a connected repo's files (read-only)", "Agents", 880, 600, Pinned: false, ComponentType: typeof(FilesApp), Color: "#4a86d8"),
        // ── unpinned: reachable via the Settings hub, Activities search, or in-app deep links ──
        // (Workspaces + Sessions were standalone admin windows fully subsumed by Board → deleted.)
        new("users",    "Users",    "user",  "Manage tenant members + roles", "Admin", 880, 600, Pinned: false, ComponentType: typeof(UsersApp), Color: "#e5a50a", Requires: Permission.ManageMembers),
        new("evidence", "Evidence", "scroll",  "Tool-invocation audit trail",   "Admin", 960, 620, Pinned: false, ComponentType: typeof(EvidenceApp), Color: "#c01c28", Requires: Permission.ViewAudit),
        new("tokens",   "API tokens", "tag", "Personal tokens and service accounts for CI, scripts and the VS Code extension", "System", 980, 620, Pinned: false, ComponentType: typeof(ApiTokensApp), Color: "#1c71d8"),   // every role: personal tokens; service accounts gated in the app (ManageApiTokens)
        new("data",     "Data", "floppy-disk", "Export this workspace; platform admins purge tenants", "Admin", 900, 600, Pinned: false, ComponentType: typeof(DataApp), Color: "#26a269", Requires: Permission.ExportData),
        new("audit",    "Activity log", "clock-counter", "Who changed what — settings, members, sign-in", "Admin", 980, 640, Pinned: false, ComponentType: typeof(AuditLogApp), Color: "#865e3c", Requires: Permission.ViewAudit),
        new("policy",   "Policy",   "shield",  "Per-tenant tool allowlist",     "Admin", 900, 620, Pinned: false, ComponentType: typeof(PolicyApp), Color: "#613583", Requires: Permission.ManageSettings),
        new("prompts",  "Prompts",  "lightning", "Tune the agents' prompts",   "Admin", 1000, 680, Pinned: false, ComponentType: typeof(PromptsApp), Color: "#c061cb", Requires: Permission.ManageSettings),
        new("agents",   "Agent profiles", "diamond", "Model + limits per agent",  "Admin", 1100, 620, Pinned: false, ComponentType: typeof(AgentProfilesApp), Color: "#1c71d8", Requires: Permission.ManageSettings),
        new("plugins",  "Plugins",  "squares-stack", "Installed extensions",  "System", 860, 600, Pinned: false, ComponentType: typeof(PluginsApp), Color: "#5e5c64"),
        new("mcp",      "MCP",      "arrow-square-out", "Upstream MCP tool servers", "System", 860, 600, Pinned: false, ComponentType: typeof(McpApp), Color: "#1a5fb4", Requires: Permission.ManageSettings),
        new("system",   "System",   "wrench","OS appearance, themes, about",  "System", 760, 600, Pinned: false, ComponentType: typeof(SystemApp), Color: "#3d3846"),
    };

    // Plugin-contributed apps, appended once at host startup (before any request is served).
    private static readonly List<DesktopApp> _plugin = new();

    /// <summary>Register plugin-contributed desktop apps (idempotent by key). Call once at startup.</summary>
    public static void RegisterPluginApps(IEnumerable<DesktopApp> apps)
    {
        foreach (var app in apps.Where(app =>
            !_builtIn.Any(a => a.Key == app.Key) && !_plugin.Any(a => a.Key == app.Key)))
        {
            _plugin.Add(app);
        }
    }

    /// <summary>All registered apps, in display order (built-ins first, then plugin apps).</summary>
    public static IReadOnlyList<DesktopApp> All => _builtIn.Concat(_plugin).ToList();

    /// <summary>Apps that appear in the dock and the pinned grid.</summary>
    public static IReadOnlyList<DesktopApp> Pinned => All.Where(a => a.Pinned).ToList();

    /// <summary>Resolve an app by key, or <c>null</c> if unknown.</summary>
    public static DesktopApp? Find(string key) =>
        All.FirstOrDefault(a => a.Key == key);

    /// <summary>All apps a user granted <paramref name="granted"/> may see (RBAC v2: each app's <see cref="DesktopApp.Requires"/>).</summary>
    public static IEnumerable<DesktopApp> VisibleAll(Permission granted) =>
        All.Where(a => a.IsVisibleTo(granted));

    /// <summary>Pinned apps a user granted <paramref name="granted"/> may see.</summary>
    public static IEnumerable<DesktopApp> VisiblePinned(Permission granted) =>
        Pinned.Where(a => a.IsVisibleTo(granted));
}
