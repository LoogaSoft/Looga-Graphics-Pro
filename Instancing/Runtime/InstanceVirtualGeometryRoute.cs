using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// The virtual geometry route of one prototype of an <see cref="InstanceRenderer"/>
    /// (<see cref="InstanceRenderer.GetVirtualGeometryRoutes"/>).
    /// </summary>
    public readonly struct InstanceVirtualGeometryRoute
    {
        /// <summary>The source prefab or scene object, or null.</summary>
        public readonly GameObject Source;

        /// <summary>The name of the prototype.</summary>
        public readonly string Name;

        /// <summary>The live instances.</summary>
        public readonly int Instances;

        /// <summary>True when the instances draw through virtual geometry now.</summary>
        public readonly bool VirtualGeometry;

        /// <summary>The virtual geometry parts (LOD0 mesh renderers), or 0.</summary>
        public readonly int Parts;

        /// <summary>The reason why the instances draw their meshes, or null.</summary>
        public readonly string Reason;

        public InstanceVirtualGeometryRoute(GameObject source, string name, int instances, bool virtualGeometry,
            int parts, string reason)
        {
            Source = source;
            Name = name;
            Instances = instances;
            VirtualGeometry = virtualGeometry;
            Parts = parts;
            Reason = reason;
        }
    }
}
