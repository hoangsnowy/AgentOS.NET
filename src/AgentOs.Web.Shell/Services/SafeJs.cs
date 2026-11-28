// AgentOs.Web.Shell/Services/SafeJs.cs
// Best-effort JS interop for UI conveniences (localStorage prefs, theme/wallpaper apply, clipboard, key listeners).
//
// .NET 11's Blazor analyzer BL0016 flags every JS interop call that is not inside a try/catch: on an interactive
// Server circuit the call throws when the browser is gone (JSDisconnectedException), the script is missing or
// threw (JSException), the call timed out (TaskCanceledException) or the component is prerendering
// (InvalidOperationException) — and an unhandled throw on the circuit's context tears the circuit down. These
// helpers are the guard for calls whose failure only means "the preference was not applied/read".

using System;
using System.Threading.Tasks;
using Microsoft.JSInterop;

namespace AgentOs.Web.Shell.Services;

/// <summary>JS interop calls that degrade instead of throwing when the browser side is unavailable.</summary>
public static class SafeJs
{
    /// <summary>Invokes <paramref name="identifier"/>; returns <see langword="false"/> instead of throwing when JS is unavailable.</summary>
    public static async Task<bool> TryInvokeVoidAsync(this IJSRuntime js, string identifier, params object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(js);
        try
        {
            await js.InvokeVoidAsync(identifier, args);
            return true;
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            return false;
        }
    }

    /// <summary>Invokes <paramref name="identifier"/> and returns its result, or <paramref name="fallback"/> when JS is unavailable.</summary>
    public static async Task<T> InvokeOrDefaultAsync<T>(this IJSRuntime js, T fallback, string identifier, params object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(js);
        try
        {
            return await js.InvokeAsync<T>(identifier, args);
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            return fallback;
        }
    }

    /// <summary>The failures that mean "the browser side is not there" — anything else is a real bug and still throws.</summary>
    public static bool IsUnavailable(Exception ex) =>
        ex is JSException or JSDisconnectedException or TaskCanceledException or InvalidOperationException;
}
