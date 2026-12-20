namespace HaishinKit.Mixer.Screens.Scene;

/// <summary>Bundled resources and declarations supplied by a live scene object.</summary>
public sealed record SceneResources(IReadOnlyDictionary<string, byte[]> Resources,
    IReadOnlyList<SceneAssetRights> Assets);

/// <summary>Supplies prepared scene resources synchronously on the capture thread.</summary>
public interface ISceneResourceProvider
{
    SceneResources GetSceneResources();
}

/// <summary>A live node that can be captured as a portable scene.</summary>
/// <remarks>Supply the node snapshot and its live children separately. Snapshot children are rebuilt from
/// the live hierarchy. Perform capture on the owning thread without modifying the tree or resource buffers.</remarks>
public interface ISceneCaptureNode
{
    ScreenObjectSnapshot Snapshot { get; }
    IReadOnlyList<ISceneCaptureNode> Children { get; }

    /// <summary>Optional live frame offset in parent pixels, before portable margins are applied.</summary>
    (int X, int Y) FrameOrigin => default;
}

public sealed partial class SceneFile
{
    /// <summary>Captures a live hierarchy and combines resources provided by each node.</summary>
    /// <remarks>Pass the whole original resources and rights ledger when editing a previously read scene.
    /// Providers run synchronously and exceptions propagate. The final JSON and credits sizes are checked on write.</remarks>
    public static SceneFile Capture(ISceneCaptureNode root, IReadOnlyDictionary<string, byte[]>? baseResources = null,
        SceneRights? baseRights = null) =>
        CaptureCore(root, node => ApplyOrigin(node.Snapshot, node.FrameOrigin), node => node.Children,
            node => node as ISceneResourceProvider, baseResources, baseRights);

    /// <summary>Recaptures a materialized snapshot tree, including providers on its renderer objects.</summary>
    /// <remarks>Pass the whole original resources and rights ledger to retain unknown and unreferenced data.</remarks>
    public static SceneFile Capture<T>(MaterializedScreenObject<T> root, IReadOnlyDictionary<string, byte[]>? baseResources = null,
        SceneRights? baseRights = null) where T : class =>
        CaptureCore(root, node => node.Snapshot, node => node.Children, node => node.Value as ISceneResourceProvider,
            baseResources, baseRights);

    private static SceneFile CaptureCore<T>(T root, Func<T, ScreenObjectSnapshot> snapshot,
        Func<T, IReadOnlyList<T>> children, Func<T, ISceneResourceProvider?> provider,
        IReadOnlyDictionary<string, byte[]>? baseResources, SceneRights? baseRights) where T : class
    {
        ArgumentNullException.ThrowIfNull(root);
        var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var assets = new Dictionary<string, SceneAssetRights>(StringComparer.Ordinal);
        var ancestors = new HashSet<T>(ReferenceEqualityComparer.Instance);
        long bytes = 0;
        Add(baseResources ?? new Dictionary<string, byte[]>(), baseRights?.Validate().Assets ?? []);
        var captured = Visit(root, 0);
        return new SceneFile(captured, resources, new SceneRights(assets.Values.ToArray()) { Scene = baseRights?.Scene });

        ScreenObjectSnapshot Visit(T node, int depth)
        {
            if (node is null || depth >= 63 || !ancestors.Add(node))
                throw new InvalidDataException("The scene capture contains a cycle or invalid hierarchy.");
            var value = snapshot(node) ?? throw new InvalidDataException("A scene node did not provide a snapshot.");
            if (provider(node) is { } source)
            {
                var provided = source.GetSceneResources();
                if (provided?.Resources is null || provided.Assets is null)
                    throw new InvalidDataException("A scene resource provider returned missing collections.");
                Add(provided.Resources, provided.Assets);
            }
            var liveChildren = children(node) ?? throw new InvalidDataException("A scene node did not provide its children.");
            var capturedChildren = new ScreenObjectSnapshot[liveChildren.Count];
            for (int index = 0; index < capturedChildren.Length; ++index)
                capturedChildren[index] = Visit(liveChildren[index], depth + 1);
            ancestors.Remove(node);
            return value with { Children = capturedChildren };
        }

        void Add(IReadOnlyDictionary<string, byte[]> incoming, IReadOnlyList<SceneAssetRights> declarations)
        {
            foreach (var (name, data) in incoming)
            {
                if (!IsResourceName(name) || data is null)
                    throw new InvalidDataException("Scene capture contains an invalid resource.");
                if (resources.TryGetValue(name, out var existing))
                {
                    if (!existing.AsSpan().SequenceEqual(data))
                        throw new InvalidDataException("Scene capture contains conflicting bytes for a resource.");
                    continue;
                }
                if (!names.Add(ResourceCaseKey(name)))
                    throw new InvalidDataException("Scene capture contains colliding resource names.");
                bytes += data.Length;
                if (resources.Count >= MaximumResourceCount || bytes > MaximumResourceBytes)
                    throw new InvalidDataException("Scene capture exceeds the resource limits.");
                resources.Add(name, data);
            }

            foreach (var asset in declarations)
            {
                if (asset is null || string.IsNullOrWhiteSpace(asset.Id))
                    throw new InvalidDataException("A scene asset must have a nonempty identifier.");
                if (assets.TryGetValue(asset.Id, out var existing))
                {
                    if (!SameDeclaration(existing, asset))
                        throw new InvalidDataException("Scene capture contains conflicting declarations for an asset ID.");
                    continue;
                }
                if (assets.Count >= SceneRights.MaximumAssetCount)
                    throw new InvalidDataException("Scene capture exceeds the asset declaration limit.");
                assets.Add(asset.Id, asset);
            }
        }
    }

    private static bool SameDeclaration(SceneAssetRights first, SceneAssetRights second) =>
        (first with { Creators = null, RightsHolders = null }) == (second with { Creators = null, RightsHolders = null }) &&
        SameNames(first.Creators, second.Creators) && SameNames(first.RightsHolders, second.RightsHolders);

    private static bool SameNames(IReadOnlyList<string>? first, IReadOnlyList<string>? second) =>
        first is null ? second is null : second is not null && first.SequenceEqual(second, StringComparer.Ordinal);

    private static ScreenObjectSnapshot ApplyOrigin(ScreenObjectSnapshot snapshot, (int X, int Y) origin)
    {
        if (snapshot is null)
            throw new InvalidDataException("A scene node did not provide a snapshot.");
        if (origin == default)
            return snapshot;
        var margin = snapshot.LayoutMargin;
        try
        {
            return snapshot with
            {
                LayoutMargin = new SceneInsets(checked(margin.Top + origin.Y), checked(margin.Left + origin.X),
                    snapshot.Size.Height <= 0 ? checked(margin.Bottom - origin.Y) : margin.Bottom,
                    snapshot.Size.Width <= 0 ? checked(margin.Right - origin.X) : margin.Right)
            };
        }
        catch (OverflowException error)
        {
            throw new InvalidDataException("The frame origin exceeds the portable scene coordinate range.", error);
        }
    }
}
