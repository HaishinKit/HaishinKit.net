namespace HaishinKit.Mixer.Screens.Scene;

/// <summary>Builds a scene hierarchy with renderer objects supplied by the application.</summary>
/// <typeparam name="T">The host renderer's object type.</typeparam>
public sealed class ScreenObjectFactory<T> where T : class
{
    private readonly Dictionary<string, Func<ScreenObjectSnapshot, IReadOnlyList<MaterializedScreenObject<T>>, SceneFile, T?>> creators =
        new(StringComparer.Ordinal);

    /// <summary>Registers or replaces a creator for an exact, case-sensitive snapshot type.</summary>
    /// <remarks>
    /// The creator receives the original snapshot, its materialized children in scene order and the source scene
    /// containing the bundled resources. Return null to keep the node without building a renderer object.
    /// </remarks>
    public void Register(string type,
        Func<ScreenObjectSnapshot, IReadOnlyList<MaterializedScreenObject<T>>, SceneFile, T?> creator)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(creator);
        lock (creators)
            creators[type] = creator;
    }

    /// <summary>Creates one materialized node for each snapshot in the source scene.</summary>
    /// <remarks>
    /// Creators run synchronously on the calling thread, after their children and even under an unregistered parent.
    /// A call uses the registrations present when it starts. Callback exceptions propagate to the caller.
    /// The source scene remains available for writing out the original snapshots and bundled resources.
    /// </remarks>
    public MaterializedScreenObject<T> Create(SceneFile scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        Dictionary<string, Func<ScreenObjectSnapshot, IReadOnlyList<MaterializedScreenObject<T>>, SceneFile, T?>> registered;
        lock (creators)
            registered = new(creators, creators.Comparer);
        return CreateNode(scene.Snapshot);

        MaterializedScreenObject<T> CreateNode(ScreenObjectSnapshot snapshot)
        {
            var children = new MaterializedScreenObject<T>[snapshot.Children.Count];
            for (int index = 0; index < children.Length; index++)
                children[index] = CreateNode(snapshot.Children[index]);

            IReadOnlyList<MaterializedScreenObject<T>> readOnlyChildren = children.Length > 0 ? Array.AsReadOnly(children) : children;
            T? rendererObject = registered.GetValueOrDefault(snapshot.Type)?.Invoke(snapshot, readOnlyChildren, scene);
            return new(snapshot, readOnlyChildren, rendererObject);
        }
    }
}

/// <summary>The result for one snapshot, including its original layout and its host renderer object if available.</summary>
public sealed class MaterializedScreenObject<T> where T : class
{
    internal MaterializedScreenObject(ScreenObjectSnapshot snapshot,
        IReadOnlyList<MaterializedScreenObject<T>> children, T? value)
    {
        Snapshot = snapshot;
        Children = children;
        Value = value;
    }

    /// <summary>The original snapshot, including layout, visibility and type-specific elements.</summary>
    public ScreenObjectSnapshot Snapshot { get; }

    /// <summary>The materialized children in their original scene order.</summary>
    public IReadOnlyList<MaterializedScreenObject<T>> Children { get; }

    /// <summary>The object returned by the registered creator, or null if it did not create one.</summary>
    public T? Value { get; }
}
