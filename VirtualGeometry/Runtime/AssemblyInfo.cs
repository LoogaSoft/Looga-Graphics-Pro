using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("LoogaSoft.VirtualGeometry.Tests.Editor")]
// The editor tools read the mesh cache and register mesh tables.
[assembly: InternalsVisibleTo("LoogaSoft.VirtualGeometry.Editor")]
[assembly: InternalsVisibleTo("LoogaSoft.GlobalIllumination.Runtime")]
// The ray data of the sun shadows.
[assembly: InternalsVisibleTo("LoogaSoft.SunRays.Runtime")]
