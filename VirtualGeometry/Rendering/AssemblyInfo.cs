using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("LoogaSoft.VirtualGeometry.Tests.Editor")]
// The package benchmark records the passes outside URP.
[assembly: InternalsVisibleTo("LoogaSoft.VirtualGeometry.Editor")]
// The ray scene of the global illumination reads the instances and the coarse meshes (VgScene.RayProxies).
[assembly: InternalsVisibleTo("LoogaSoft.GlobalIllumination.Runtime")]
// The ray data of the sun shadows.
[assembly: InternalsVisibleTo("LoogaSoft.SunRays.Runtime")]
