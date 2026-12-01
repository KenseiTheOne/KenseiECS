namespace KenseiECS {
    /// <summary>
    /// Observes entities entering and leaving a filter. Register via filter.AddListener().
    /// Callbacks run synchronously inside the structural change that caused them,
    /// so the entity is alive on enter and may already be dying on leave. The one exception
    /// on enter: a component that a listener adds to an entity whose DestroyEntity is running
    /// lets the dying entity (IsAlive false) enter the filters it matches, together with the
    /// components the destroy has not removed yet, until the destroy removes that component too.
    /// A listener that re-adds components to dying entities should check IsAlive in OnEntityAdded.
    /// Every listener hears an entity enter and leave alternately, in the order of the changes, and the
    /// last call it got matches what the filter holds. A listener may undo the change it is told about:
    /// remove a component (or destroy the entity) in OnEntityAdded, add one back in OnEntityRemoved. The
    /// nested change (also one made further in, from a callback of another entity's change) is told
    /// only to the listeners that heard of the change it undoes, and the listeners after the one that
    /// undid it hear of neither. A listener hears the changes that happen after it subscribed: one
    /// subscribed during a notification is not told of that change, but of the changes after it,
    /// nested ones included.
    /// If a listener throws, the exception leaves the Add or Remove that caused the call after the
    /// world is consistent: the filters not updated yet are updated, and an entity that lost its last
    /// component is destroyed. The listeners not called yet are not called for that change.
    /// </summary>
    public interface IFilterListener {
        /// <summary> Called when an entity starts matching <paramref name="filter"/>. </summary>
        void OnEntityAdded(Filter filter, int entityIndex);
        /// <summary> Called when an entity stops matching <paramref name="filter"/>. </summary>
        void OnEntityRemoved(Filter filter, int entityIndex);
    }
}
