using System.Reflection;

namespace ClefBridge;

internal static class UiAutomationSelfTests
{
    public static async Task RunAsync()
    {
        var dialog = new Node();
        var window = new Node();
        var playbar = window.Add(new Node());
        playbar.Add(new Node(id: "ShuffleButton"));
        var favorite = playbar.Add(new Node(name: "Ajouter aux favoris", type: Uia.ButtonControlType));
        var decoyFavorite = window.Add(new Node(name: "Ajouter aux favoris", type: Uia.ButtonControlType));
        var sidebar = window.Add(new Node(id: "Sidebar_Header_Playlists"));
        var playlist = sidebar.Add(new Node(id: "1:IKIND:ePlaylist", name: "Jazz",
            className: "Microsoft.UI.Xaml.Controls.NavigationViewItem"));
        var oldPlay = window.Add(new Node(name: "Jazz Classics", type: Uia.GroupControlType))
            .Add(new Node(id: "PlayButton"));
        var newPlay = new Node(id: "PlayButton");
        var invocations = new List<string>();

        favorite.Patterns[Uia.InvokePattern] = Invoke(() => invocations.Add("favorite"));
        decoyFavorite.Patterns[Uia.InvokePattern] = Invoke(() => invocations.Add("artist"));
        playlist.Patterns[Uia.InvokePattern] = Invoke(() =>
        {
            invocations.Add("navigate");
            window.Add(new Node(name: "Jazz, playlist", type: Uia.GroupControlType)).Add(newPlay);
        });
        oldPlay.Patterns[Uia.InvokePattern] = Invoke(() => invocations.Add("wrong playlist"));
        newPlay.Patterns[Uia.InvokePattern] = Invoke(() => invocations.Add("play"));

        using var resolver = new UiAutomationResolver(FakeAutomation(), () => [dialog.Element, window.Element]);

        var playlists = await resolver.ListPlaylistsAsync() as Array;
        Require(playlists?.Length == 1, "find the playlist sidebar in the second Apple Music window");
        await resolver.FavoriteAsync();
        await resolver.PlayPlaylistAsync("1:IKIND:ePlaylist");
        Require(invocations.SequenceEqual(new[] { "favorite", "navigate", "play" }),
            "invoke the French playback star, navigate the selected playlist, and invoke its own play button");

        playbar.Children.Remove(favorite);
        var expectedError = false;
        try { await resolver.FavoriteAsync(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("now-playing favorite")) { expectedError = true; }
        Require(expectedError && !invocations.Contains("artist"), "never invoke the unrelated artist favorite button");

        var english = playbar.Add(new Node(name: "Favorite", type: Uia.ButtonControlType));
        english.Patterns[Uia.InvokePattern] = Invoke(() => invocations.Add("english"));
        await resolver.FavoriteAsync();
        Require(invocations.Last() == "english", "retain support for the English favorite button");

        var second = sidebar.Add(new Node(id: "2:IKIND:ePlaylist", name: "Jazz Favorites"));
        second.Patterns[Uia.SelectionItemPattern] = Stub<IUIAutomationSelectionItemPattern>((method, _) =>
        {
            Require(method == nameof(IUIAutomationSelectionItemPattern.Select), "select a playlist with SelectionItem");
            invocations.Add("select");
        });
        expectedError = false;
        try { await resolver.PlayPlaylistAsync("2:IKIND:ePlaylist"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("playlist play button")) { expectedError = true; }
        Require(expectedError && invocations.Last() == "select",
            "never play the previous page when the selected playlist has not opened");
    }

    private static void Require(bool value, string scenario)
    {
        if (!value) throw new InvalidOperationException($"Self-test failed: {scenario}");
    }

    private static IUIAutomation FakeAutomation() => Stub<IUIAutomation>((method, args) =>
    {
        switch (method)
        {
            case nameof(IUIAutomation.CompareElements):
                args[2] = ReferenceEquals(args[0], args[1]) ? 1 : 0;
                break;
            case nameof(IUIAutomation.get_RawViewWalker):
                args[0] = Stub<IUIAutomationTreeWalker>((_, walkerArgs) =>
                    walkerArgs[1] = ((Proxy)walkerArgs[0]!).Node?.Parent?.Element);
                break;
            case nameof(IUIAutomation.CreatePropertyCondition):
                var propertyId = (int)args[0]!;
                var value = args[1];
                args[2] = Condition(node => Equals(node.Property(propertyId), value));
                break;
            case nameof(IUIAutomation.CreateAndCondition):
                var a = (Proxy)args[0]!;
                var b = (Proxy)args[1]!;
                args[2] = Condition(node => a.Predicate!(node) && b.Predicate!(node));
                break;
            default: throw new NotSupportedException(method);
        }
    });

    private static IUIAutomationCondition Condition(Func<Node, bool> predicate)
    {
        var condition = Stub<IUIAutomationCondition>((_, _) => throw new NotSupportedException());
        ((Proxy)condition).Predicate = predicate;
        return condition;
    }

    private static IUIAutomationInvokePattern Invoke(Action action) =>
        Stub<IUIAutomationInvokePattern>((_, _) => action());

    private static T Stub<T>(Action<string, object?[]> handler) where T : class
    {
        var instance = DispatchProxy.Create<T, Proxy>();
        ((Proxy)(object)instance).Handler = handler;
        return instance;
    }

    public class Proxy : DispatchProxy
    {
        internal Action<string, object?[]> Handler { get; set; } = null!;
        internal Node? Node { get; set; }
        internal Func<Node, bool>? Predicate { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Handler(method!.Name, args ?? []);
            return null;
        }
    }

    internal sealed class Node
    {
        internal IUIAutomationElement Element { get; }
        internal Node? Parent { get; private set; }
        internal List<Node> Children { get; } = [];
        internal Dictionary<int, object> Patterns { get; } = new();
        private readonly Dictionary<int, object> _properties;

        internal Node(string id = "", string name = "", int type = 0, string className = "")
        {
            _properties = new()
            {
                [Uia.AutomationIdProperty] = id,
                [Uia.NameProperty] = name,
                [Uia.ControlTypeProperty] = type,
                [Uia.ClassNameProperty] = className
            };
            Element = Stub<IUIAutomationElement>(Handle);
            ((Proxy)Element).Node = this;
        }

        internal Node Add(Node child)
        {
            child.Parent = this;
            Children.Add(child);
            return child;
        }

        internal object? Property(int id) => _properties.GetValueOrDefault(id);

        private IEnumerable<Node> Descendants() => Children.SelectMany(
            child => new[] { child }.Concat(child.Descendants()));

        private void Handle(string method, object?[] args)
        {
            switch (method)
            {
                case nameof(IUIAutomationElement.GetCurrentPropertyValue):
                    args[1] = Property((int)args[0]!);
                    break;
                case nameof(IUIAutomationElement.GetCurrentPattern):
                    args[1] = Patterns.GetValueOrDefault((int)args[0]!);
                    break;
                case nameof(IUIAutomationElement.FindFirst):
                case nameof(IUIAutomationElement.FindAll):
                    var matches = Descendants().Where(((Proxy)args[1]!).Predicate!).ToArray();
                    args[2] = method == nameof(IUIAutomationElement.FindFirst)
                        ? matches.FirstOrDefault()?.Element
                        : Stub<IUIAutomationElementArray>((arrayMethod, arrayArgs) =>
                        {
                            if (arrayMethod == nameof(IUIAutomationElementArray.get_Length))
                                arrayArgs[0] = matches.Length;
                            else
                                arrayArgs[1] = matches[(int)arrayArgs[0]!].Element;
                        });
                    break;
                default: throw new NotSupportedException(method);
            }
        }
    }
}
