using System.Runtime.CompilerServices;

// The TerrainData adapter uses captured prototype geometry without another copy.
[assembly: InternalsVisibleTo("LoogaSoft.Terrain.Instances")]
[assembly: InternalsVisibleTo("LoogaSoft.Instancing.Universal")]

[assembly: InternalsVisibleTo("LoogaSoft.Instancing.Tests.Editor")]
[assembly: InternalsVisibleTo("LoogaSoft.Instancing.Editor")]
// The virtual geometry tests check the resolve pass name and the prototype parts.
[assembly: InternalsVisibleTo("LoogaSoft.VirtualGeometry.Tests.Editor")]
