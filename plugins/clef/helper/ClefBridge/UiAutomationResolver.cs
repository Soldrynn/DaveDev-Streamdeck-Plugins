using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClefBridge;

/// <summary>
/// Reaches the Apple Music for Windows controls that the Windows media session
/// does not expose (shuffle, repeat, favorite, playlists) through UI Automation,
/// the accessibility API. No keyboard or mouse input is synthesized, and the app
/// window can stay minimized.
/// </summary>
internal sealed class UiAutomationResolver : IDisposable
{
    private const string ProcessName = "AppleMusic";
    private const string ShuffleId = "ShuffleButton";
    private const string RepeatId = "RepeatButton";
    private const string PlaylistHeaderId = "Sidebar_Header_Playlists";
    private const string PagePlayId = "PlayButton";
    private const string PlaylistIdSuffix = "IKIND:ePlaylist";
    private const string NavigationItemClass = "Microsoft.UI.Xaml.Controls.NavigationViewItem";
    private const string HeaderGroupClass = "NamedContainerAutomationPeer";
    private static readonly string[] FavoriteNames = ["Favorite", "Add to Favorites", "Ajouter aux favoris", "Favoris"];
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(250);
    private static readonly bool Diagnostics = Environment.GetEnvironmentVariable("CLEF_UI_DIAGNOSTICS") == "1";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly object _gate = new();
    private IUIAutomation? _automation;
    private UiSnapshot _snapshot = new(false);
    private bool _disposed;
    private DateTimeOffset _lastErrorLoggedAt = DateTimeOffset.MinValue;

    private readonly Func<IEnumerable<IUIAutomationElement>>? _testWindows;

    public UiAutomationResolver() { }

    internal UiAutomationResolver(IUIAutomation automation, Func<IEnumerable<IUIAutomationElement>> windows)
    {
        _automation = automation;
        _testWindows = windows;
    }

    public event Action? Changed;
    public UiSnapshot Snapshot { get { lock (_gate) return _snapshot; } }

    public Task RefreshAsync() => RunAsync(() => { ReadState(); return null; }, swallow: true);

    public Task SetShuffleAsync(bool? desired) => RunAsync(() =>
    {
        var shuffle = FindInAppleMusic(window => Find(window, Uia.AutomationIdProperty, ShuffleId), "shuffle button");
        var toggle = Pattern<IUIAutomationTogglePattern>(shuffle, Uia.TogglePattern);
        toggle.get_CurrentToggleState(out var state);
        var active = state == Uia.ToggleOn;
        if (desired is null || desired.Value != active) toggle.Toggle();
        Thread.Sleep(SettleDelay);
        ReadState();
        return null;
    });

    public Task SetRepeatAsync(string? desired) => RunAsync(() =>
    {
        var cycle = desired is null or "cycle";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var repeat = FindInAppleMusic(window => Find(window, Uia.AutomationIdProperty, RepeatId), "repeat button");
            var current = RepeatModeFromName(Text(repeat, Uia.NameProperty));
            if (!cycle && current == desired) break;
            Pattern<IUIAutomationInvokePattern>(repeat, Uia.InvokePattern).Invoke();
            Thread.Sleep(SettleDelay);
            if (cycle || current == "unknown") break;
        }
        ReadState();
        return null;
    });

    public Task FavoriteAsync() => RunAsync(() =>
    {
        var favorite = FindInAppleMusic(FindPlaybackFavorite, "now-playing favorite button");
        Pattern<IUIAutomationInvokePattern>(favorite, Uia.InvokePattern).Invoke();
        return null;
    });

    public Task<object?> ListPlaylistsAsync() => RunAsync(() =>
    {
        var window = FindInAppleMusic(window => HasPlaylistSidebar(window) ? window : null, "playlist sidebar");
        var items = FindPlaylists(window);
        if (items.Count == 0)
        {
            ExpandPlaylistHeader(window);
            items = FindPlaylists(window);
        }
        return items.Select(item => new { id = item.Id, name = item.Name }).ToArray();
    });

    public Task PlayPlaylistAsync(string id) => RunAsync(() =>
    {
        if (string.IsNullOrWhiteSpace(id) || !id.EndsWith(PlaylistIdSuffix, StringComparison.Ordinal))
            throw new InvalidOperationException("Choose a playlist for this key first.");
        var window = FindInAppleMusic(window => HasPlaylistSidebar(window) ? window : null, "playlist sidebar");
        var item = Find(window, Uia.AutomationIdProperty, id);
        if (item is null)
        {
            ExpandPlaylistHeader(window);
            item = Require(Find(window, Uia.AutomationIdProperty, id), "playlist");
        }
        var name = Text(item, Uia.NameProperty);
        if (TryPattern<IUIAutomationSelectionItemPattern>(item, Uia.SelectionItemPattern) is { } selection)
            selection.Select();
        else
            Pattern<IUIAutomationInvokePattern>(item, Uia.InvokePattern).Invoke();
        // Wait for the playlist page itself, not a Play button left over from the previous page:
        // the page header is a named group whose name starts with the playlist name.
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2.5);
        IUIAutomationElement? play = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            Thread.Sleep(120);
            play = FindPlaylistPlayButton(window, name);
            if (play is not null) break;
        }
        Pattern<IUIAutomationInvokePattern>(Require(play, "playlist play button"), Uia.InvokePattern).Invoke();
        return null;
    });

    /// <summary>Maps the repeat button's accessible name to a mode. English names only.</summary>
    public static string RepeatModeFromName(string? name)
    {
        var text = (name ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Length == 0) return "unknown";
        if (text.StartsWith("do not") || text.StartsWith("don't") || text.Contains("off")) return "off";
        if (text.Contains("one") || text.Contains("song") || text.Contains("track")) return "one";
        if (text.Contains("all") || text == "repeat") return "all";
        return "unknown";
    }

    private async Task<object?> RunAsync(Func<object?> operation, bool swallow = false)
    {
        if (_disposed) return null;
        await _lock.WaitAsync();
        try
        {
            var work = Task.Run(operation);
            var completed = await Task.WhenAny(work, Task.Delay(OperationTimeout));
            if (completed != work)
            {
                throw new TimeoutException("Apple Music for Windows did not respond to the interface request.");
            }
            return await work;
        }
        catch (InvalidOperationException) when (swallow)
        {
            SetSnapshot(new(false));
            return null;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // UIA surfaces failures as COMException, InvalidCastException, UnauthorizedAccessException,
            // ArgumentException, and more; none of them may escape into the helper's watchdog.
            SetSnapshot(new(false));
            if (!swallow) throw new InvalidOperationException(ex is TimeoutException ? ex.Message : "Apple Music for Windows interface is unavailable.", ex);
            LogThrottled($"UI automation refresh: {ex.Message}");
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    private void ReadState()
    {
        IUIAutomationElement? shuffle = null;
        IUIAutomationElement? repeat = null;
        foreach (var window in (_testWindows?.Invoke() ?? AppleMusicWindows()))
        {
            shuffle ??= Find(window, Uia.AutomationIdProperty, ShuffleId);
            repeat ??= Find(window, Uia.AutomationIdProperty, RepeatId);
            if (shuffle is not null && repeat is not null) break;
        }
        if (shuffle is null && repeat is null)
        {
            SetSnapshot(new(false));
            return;
        }
        bool? shuffleActive = null;
        if (shuffle is not null)
        {
            Pattern<IUIAutomationTogglePattern>(shuffle, Uia.TogglePattern).get_CurrentToggleState(out var state);
            shuffleActive = state == Uia.ToggleOn;
        }
        var repeatMode = repeat is null ? null : RepeatModeFromName(Text(repeat, Uia.NameProperty));
        SetSnapshot(new(true, shuffleActive, repeatMode));
    }

    private IUIAutomationElement FindInAppleMusic(
        Func<IUIAutomationElement, IUIAutomationElement?> match, string what)
    {
        var foundWindow = false;
        foreach (var window in (_testWindows?.Invoke() ?? AppleMusicWindows()))
        {
            foundWindow = true;
            var element = match(window);
            if (element is not null) return element;
        }

        if (!foundWindow) throw new InvalidOperationException("Apple Music for Windows window is not open.");
        throw new InvalidOperationException($"Apple Music for Windows {what} was not found. Open the full Apple Music window and try again.");
    }

    private bool HasPlaylistSidebar(IUIAutomationElement window) =>
        Find(window, Uia.AutomationIdProperty, PlaylistHeaderId) is not null;

    private IEnumerable<IUIAutomationElement> AppleMusicWindows()
    {
        var processes = Process.GetProcessesByName(ProcessName);
        try
        {
            if (processes.Length == 0) yield break;
            var automation = _automation ??= (IUIAutomation)(object)new CUIAutomationComObject();
            automation.GetRootElement(out var root);
            foreach (var process in processes)
            {
                automation.CreatePropertyCondition(Uia.ProcessIdProperty, process.Id, out var condition);
                root.FindAll(Uia.TreeScopeChildren, condition, out var windows);
                if (windows is null) continue;
                windows.get_Length(out var length);
                if (Diagnostics) Trace($"Found {length} Apple Music window(s) for process {process.Id}.");
                for (var i = 0; i < length; i++)
                {
                    windows.GetElement(i, out var window);
                    yield return window;
                }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private IUIAutomationElement? Find(IUIAutomationElement parent, int propertyId, object value)
    {
        _automation!.CreatePropertyCondition(propertyId, value, out var condition);
        parent.FindFirst(Uia.TreeScopeDescendants, condition, out var found);
        return found;
    }

    private IUIAutomationElement? FindPlaybackFavorite(IUIAutomationElement window)
    {
        var anchor = Find(window, Uia.AutomationIdProperty, ShuffleId) ??
            Find(window, Uia.AutomationIdProperty, RepeatId);
        if (anchor is null) return null;

        _automation!.get_RawViewWalker(out var walker);
        walker.GetParentElement(anchor, out var playback);
        for (var depth = 0; playback is not null && depth < 6; depth++)
        {
            _automation.CompareElements(playback, window, out var atWindow);
            // The content area has similarly named buttons for artists and albums.
            if (atWindow != 0 || HasPlaylistSidebar(playback)) break;
            foreach (var name in FavoriteNames)
            {
                _automation.CreatePropertyCondition(Uia.NameProperty, name, out var byName);
                _automation.CreatePropertyCondition(Uia.ControlTypeProperty, Uia.ButtonControlType, out var byType);
                _automation.CreateAndCondition(byName, byType, out var condition);
                playback.FindFirst(Uia.TreeScopeDescendants, condition, out var found);
                if (found is not null) return found;
            }
            walker.GetParentElement(playback, out playback);
        }
        return null;
    }

    private List<(string Id, string Name)> FindPlaylists(IUIAutomationElement window)
    {
        var result = new List<(string, string)>();
        _automation!.CreatePropertyCondition(Uia.ClassNameProperty, NavigationItemClass, out var condition);
        window.FindAll(Uia.TreeScopeDescendants, condition, out var items);
        if (items is null) return result;
        items.get_Length(out var length);
        for (var i = 0; i < length; i++)
        {
            items.GetElement(i, out var item);
            var id = Text(item, Uia.AutomationIdProperty);
            if (!id.EndsWith(PlaylistIdSuffix, StringComparison.Ordinal)) continue;
            var name = Text(item, Uia.NameProperty);
            if (name.Length == 0) continue;
            result.Add((id, name));
        }
        return result;
    }

    private IUIAutomationElement? FindPlaylistPlayButton(IUIAutomationElement window, string playlistName)
    {
        if (playlistName.Length == 0) return null;
        _automation!.CreatePropertyCondition(Uia.ClassNameProperty, HeaderGroupClass, out var byClass);
        _automation.CreatePropertyCondition(Uia.ControlTypeProperty, Uia.GroupControlType, out var byType);
        return MatchGroup(byClass) ?? MatchGroup(byType);

        IUIAutomationElement? MatchGroup(IUIAutomationCondition condition)
        {
            window.FindAll(Uia.TreeScopeDescendants, condition, out var groups);
            if (groups is null) return null;
            groups.get_Length(out var length);
            for (var i = 0; i < length; i++)
            {
                groups.GetElement(i, out var group);
                if (!IsPlaylistHeading(Text(group, Uia.NameProperty), playlistName)) continue;
                var play = Find(group, Uia.AutomationIdProperty, PagePlayId);
                if (play is not null) return play;
            }
            return null;
        }
    }

    internal static bool IsPlaylistHeading(string heading, string playlistName) =>
        playlistName.Length > 0 && (heading.Equals(playlistName, StringComparison.Ordinal) ||
            heading.StartsWith(playlistName + ",", StringComparison.Ordinal) ||
            heading.StartsWith(playlistName + "\n", StringComparison.Ordinal) ||
            heading.StartsWith(playlistName + "\r", StringComparison.Ordinal));

    private void ExpandPlaylistHeader(IUIAutomationElement window)
    {
        var header = Find(window, Uia.AutomationIdProperty, PlaylistHeaderId);
        if (header is null) return;
        header.GetCurrentPattern(Uia.ExpandCollapsePattern, out var pattern);
        if (pattern is IUIAutomationExpandCollapsePattern expand)
        {
            expand.Expand();
            Thread.Sleep(SettleDelay);
        }
    }

    private static T Pattern<T>(IUIAutomationElement element, int patternId) where T : class
    {
        return TryPattern<T>(element, patternId) ??
            throw new InvalidOperationException("Apple Music for Windows control does not support this action.");
    }

    private static T? TryPattern<T>(IUIAutomationElement element, int patternId) where T : class
    {
        element.GetCurrentPattern(patternId, out var pattern);
        return pattern as T;
    }

    private static string Text(IUIAutomationElement element, int propertyId)
    {
        element.GetCurrentPropertyValue(propertyId, out var value);
        return value as string ?? string.Empty;
    }

    private static IUIAutomationElement Require(IUIAutomationElement? element, string what) =>
        element ?? throw new InvalidOperationException($"Apple Music for Windows {what} was not found.");

    private void SetSnapshot(UiSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_snapshot == snapshot) return;
            _snapshot = snapshot;
        }
        Changed?.Invoke();
    }

    private void LogThrottled(string message)
    {
        if (DateTimeOffset.UtcNow - _lastErrorLoggedAt < TimeSpan.FromSeconds(30)) return;
        _lastErrorLoggedAt = DateTimeOffset.UtcNow;
        Console.Error.WriteLine(message);
    }

    private static void Trace(string message) => Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");

    public void Dispose()
    {
        // A worker abandoned by a timeout may still be running; keep the automation object
        // alive for it and let the process exit reclaim everything.
        _disposed = true;
    }
}
