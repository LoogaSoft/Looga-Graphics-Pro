using System.Globalization;

namespace LoogaSoft.Instancing
{
    /// <summary>Diagnostics: the prototype part that decided the wanted mip of a texture.</summary>
    public readonly struct TextureMipReason
    {
        /// <summary>The wanted mip after the bias, the quality level and the level of Unity Renderers.</summary>
        public readonly int Mip;
        /// <summary>Meters per UV unit of the mesh. Zero when it is unknown, which gives mip 0.</summary>
        public readonly float Density;
        public readonly float Scale;
        /// <summary>The nearest distance to the camera in meters.</summary>
        public readonly float Distance;
        public readonly int Lod;
        public readonly float Tile;
        public readonly string Mesh;
        public readonly string Material;
        /// <summary>True: the distance of the nearest instance. False: the distance of the nearest world cell.</summary>
        public readonly bool Nearest;

        public TextureMipReason(int mip, float density, float scale, float distance, int lod, float tile, string mesh,
            string material, bool nearest)
        {
            Mip = mip;
            Density = density;
            Scale = scale;
            Distance = distance;
            Lod = lod;
            Tile = tile;
            Mesh = mesh;
            Material = material;
            Nearest = nearest;
        }

        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "mip {0} | density {1:F3} | scale {2:F2} | distance {3:F1} | lod {4} | tile {5:F2} | {6} | {7} | {8}", Mip, Density,
                Scale, Distance, Lod, Tile, Mesh, Material, Nearest ? "nearest" : "cells");
        }
    }
}
