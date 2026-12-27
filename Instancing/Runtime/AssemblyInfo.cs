using System.Runtime.CompilerServices;

// The TerrainData adapter uses captured prototype geometry without another copy.
[assembly: InternalsVisibleTo("LoogaSoft.Terrain.Instances")]
[assembly: InternalsVisibleTo("LoogaSoft.Instancing.Universal")]

[assembly: InternalsVisibleTo("LoogaSoft.Instancing.Tests.Editor")]
[assembly: InternalsVisibleTo("LoogaSoft.Instancing.Editor")]
// Virtual geometry ranges read the transforms of GPU-resident populations in the shared InstanceStore.
[assembly: InternalsVisibleTo("LoogaSoft.VirtualGeometry.Rendering")]
// The virtual geometry tests check the resolve pass name and the prototype parts.
[assembly: InternalsVisibleTo("LoogaSoft.VirtualGeometry.Tests.Editor")]
[assembly: InternalsVisibleTo("LoogaSoft.GlobalIllumination.Runtime")]
// The ray data of the sun shadows.
[assembly: InternalsVisibleTo("LoogaSoft.SunRays.Runtime")]
