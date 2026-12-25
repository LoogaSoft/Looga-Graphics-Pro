using System;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>What a sky body looks like.</summary>
    public enum LoogaSkyBodyLook
    {
        /// <summary>The star of the sky. The sun light and the sun disk follow it.</summary>
        Sun = 0,

        /// <summary>A sphere that its star lights, with an optional ring.</summary>
        Planet = 1,

        /// <summary>A flat picture, for example a space station or a wreck.</summary>
        Flat = 2,

        /// <summary>A glowing line across the sky, for example an orbital ring or a space elevator.</summary>
        Arc = 3
    }

    /// <summary>How a sky body gets its place in the sky.</summary>
    public enum LoogaSkyBodyPlacement
    {
        /// <summary>A fixed direction and size in the sky, at every time.</summary>
        Placed = 0,

        /// <summary>The body moves on its orbit. Direction, size and phase come from the orbit.</summary>
        Orbiting = 1
    }

    /// <summary>
    /// One body of a sky profile. The bodies make a tree: each one can orbit another one. The player stands on the
    /// observer body of the profile.
    /// </summary>
    [Serializable]
    public sealed class LoogaSkyBody
    {
        /// <summary>The parent id of a body that orbits nothing.</summary>
        public const int NoParent = 0;

        public string name = "New Body";
        [HideInInspector] public int id;
        public bool enabled = true;
        public LoogaSkyBodyLook look = LoogaSkyBodyLook.Planet;

        [Tooltip("The body that this body orbits.")]
        [HideInInspector] public int parentId = NoParent;

        public LoogaSkyBodyPlacement placement = LoogaSkyBodyPlacement.Placed;

        [Tooltip("Compass direction in degrees. 0 = north (+Z), 90 = east (+X).")]
        [Range(0f, 360f)]
        public float azimuth = 180f;

        [Tooltip("Height above the horizon in degrees.")]
        [Range(-90f, 90f)]
        public float elevation = 30f;

        [Tooltip("Half the size of the disc in degrees. The moon of Earth is 0.26.")]
        [Range(0.01f, 60f)]
        public float angularRadius = 5f;

        [Tooltip("Turns the body around the view direction, in degrees.")]
        [Range(-180f, 180f)]
        public float roll;

        [Tooltip("Leans the north pole of a planet toward the viewer, in degrees. At 0 a ring is seen exactly from the side.")]
        [Range(-90f, 90f)]
        public float lean;

        [Tooltip("Radius of the body in km. For a placed body it only decides which body is in front: a larger radius at " +
            "the same size is farther away.")]
        [Min(0.001f)]
        public float radiusKm = 6000f;

        [Tooltip("Distance to the parent in km.")]
        [Min(0.001f)]
        public double distanceKm = 400000.0;

        [Tooltip("Days for one orbit. A day is 24 hours of the sky clock.")]
        [Min(0.0001f)]
        public double periodDays = 28.0;

        [Tooltip("Place on the orbit at day 0, in degrees.")]
        [Range(0f, 360f)]
        public float startAngle;

        [Tooltip("Tilt of the orbit in degrees.")]
        [Range(0f, 180f)]
        public float inclination;

        [Tooltip("Direction of the orbit tilt in degrees.")]
        [Range(0f, 360f)]
        public float ascendingNode;

        [Tooltip("0 = round orbit, near 1 = long oval.")]
        [Range(0f, 0.95f)]
        public float eccentricity;

        [Tooltip("Direction of the nearest point of an oval orbit in degrees.")]
        [Range(0f, 360f)]
        public float periapsis;

        [Tooltip("Tilt of the spin axis in degrees. On the observer body it makes the seasons.")]
        [Range(0f, 180f)]
        public float axisTilt;

        [Tooltip("Direction of the axis tilt in degrees.")]
        [Range(0f, 360f)]
        public float axisDirection;

        [Tooltip("Hours for one turn of the surface. 0 = it does not turn.")]
        public float spinHours;

        [Tooltip("The observer always shows the same side to its parent, as the moon does to Earth. The parent then stays at " +
            "one place in the sky, and one day is one orbit.")]
        public bool sameSideToParent;

        [Tooltip("Place of the parent in the sky with Same Side To Parent, in degrees west of the noon direction.")]
        [Range(-180f, 180f)]
        public float parentHourAngle;

        [Tooltip("Surface texture. Planet: a map with the poles at the top and the bottom. Flat: a picture with alpha.")]
        public Texture2D surface;

        [ColorUsage(false, true)]
        public Color tint = Color.white;

        [Tooltip("Light of the dark side by day, as a part of the sunlight. It makes the dark part of the disc easier to see in " +
            "a bright sky. It fades out at sunset.")]
        [Range(0f, 0.2f)]
        public float nightLight;

        [Tooltip("How much the edge of the disc gets darker. A thick atmosphere does this.")]
        [Range(0f, 1f)]
        public float limbDarkening = 0.35f;

        [Tooltip("Colour of the atmosphere at the edge.")]
        [ColorUsage(false, false)]
        public Color rimColor = new Color(0.62f, 0.8f, 1f);

        [Range(0f, 2f)]
        public float rimStrength;

        [Tooltip("Light that the body gives by itself, in Unity light units.")]
        [ColorUsage(false, true)]
        public Color glow = Color.black;

        [Tooltip("Outer edge of the ring in planet radii. 0 = no ring.")]
        [Range(0f, 6f)]
        public float ringOuter;

        [Tooltip("Inner edge of the ring in planet radii.")]
        [Range(1f, 6f)]
        public float ringInner = 1.3f;

        [Tooltip("Ring picture from the inner edge (left) to the outer edge (right), with alpha. Empty = plain bands.")]
        public Texture2D ringTexture;

        [Tooltip("Colour of the ring. Alpha = how solid it is.")]
        public Color ringColor = new Color(0.8f, 0.75f, 0.65f, 0.5f);

        [Tooltip("Length of the line in degrees.")]
        [Range(1f, 360f)]
        public float arcLength = 180f;

        [Tooltip("Width of the line in degrees.")]
        [Range(0.001f, 5f)]
        public float arcWidth = 0.1f;

        [Tooltip("The body dims the sunlight while it covers the sun (eclipse).")]
        public bool blocksSun = true;

        [Tooltip("The ambient light, the reflections and the haze include the light of this body.")]
        public bool lightsScene = true;

        /// <summary>True when the body is drawn. The sky draws the sun itself.</summary>
        internal bool IsDrawn => enabled && look != LoogaSkyBodyLook.Sun;
    }
}
