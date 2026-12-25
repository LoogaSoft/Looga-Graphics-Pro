namespace LoogaSoft.GlobalIllumination
{
    /// <summary>How the global illumination traces its rays. Both ray modes store the same light.</summary>
    public enum LoogaGiMode
    {
        /// <summary>No global illumination: the ambient light with the sky visibility.</summary>
        Off,
        /// <summary>Compute shader rays, for graphics cards without ray tracing hardware.</summary>
        Software,
        /// <summary>Ray tracing hardware.</summary>
        Hardware
    }
}
