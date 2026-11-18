namespace LoogaSoft.Instancing
{
    /// <summary>
    /// A component on an entry owner, such as a placement stamp, that gives the entries of the owner a group.
    /// A source that fills an InstanceSet reads it and passes it to InstanceSet.SetEntry.
    /// </summary>
    /// <remarks>
    /// Shaders with the tag LoogaInstanceAppearance = Data read the group as the whole part of _LoogaInstanceData Y.
    /// For example, Looga Graphics Pro region grades use it to give the plants of one stamp their own shades.
    /// </remarks>
    public interface IInstanceGroupSource
    {
        /// <summary>Group from 0 to InstanceSet.MaxGroup. 0 means none.</summary>
        int InstanceGroup { get; }
    }
}
