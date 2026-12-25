using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// The place of one body in the sky of this moment. Directions are unit vectors in world space.
    /// </summary>
    public struct LoogaSkyBodyView
    {
        public LoogaSkyBody Body;
        public Vector3 Direction;
        /// <summary>Half the size of the disc in radians.</summary>
        public float AngularRadius;
        public double Distance;
        /// <summary>Direction from the body to its star. Zero = the direction of the sun light.</summary>
        public Vector3 LightDirection;
        /// <summary>The north pole of the body.</summary>
        public Vector3 Axis;
        /// <summary>The direction of the middle of the surface map, at a right angle to the axis.</summary>
        public Vector3 Meridian;
    }

    /// <summary>
    /// Calculates the sky of the observer from the orbits of a profile. Every place comes from a formula for the time, not
    /// from steps, so the same time always gives the same sky.
    /// Orbit space is right-handed with +z as the north of the orbits. World space is +x east, +y up, +z north.
    /// </summary>
    internal sealed class LoogaSkyOrbits
    {
        private const int MaxDepth = 8;
        private const int KeplerSteps = 6;
        private static readonly double3 North = new double3(0.0, 0.0, 1.0);

        private readonly List<LoogaSkyBodyView> _views = new List<LoogaSkyBodyView>();
        private LoogaSkyProfile _profile;
        private LoogaSkyBody _observer;
        private LoogaSkyBody _sun;
        private double _time;
        private double _hourAngle;
        private double3 _observerPosition;
        // The world axes of the observer in orbit space.
        private double3 _east;
        private double3 _up;
        private double3 _north;

        /// <summary>The drawn bodies, from far to near.</summary>
        public IReadOnlyList<LoogaSkyBodyView> Views => _views;

        /// <summary>The direction to the sun for the last evaluation.</summary>
        public Vector3 SunDirection { get; private set; }

        /// <summary>Turns a direction from orbit space to world space. The stars stand still in orbit space.</summary>
        public Matrix4x4 StarRotation { get; private set; } = Matrix4x4.identity;

        /// <summary>Calculates the sky for a day and a local hour. 12 = the highest sun of that day.</summary>
        public void Evaluate(LoogaSkyProfile profile, double day, float hour)
        {
            _views.Clear();
            _profile = profile;
            SunDirection = Vector3.up;
            if (profile == null) return;

            _time = day + hour / LoogaSkyProfile.HoursPerDay;
            _hourAngle = math.radians((hour - 12.0) * 360.0 / LoogaSkyProfile.HoursPerDay);
            _observer = profile.FindBody(profile.ObserverId);
            _sun = FindSun(profile);
            SetObserver();
            for (int index = 0; index < profile.Bodies.Count; index++)
            {
                LoogaSkyBody body = profile.Bodies[index];
                if (body == null || !body.IsDrawn || body == _observer) continue;

                InsertByDistance(body.placement == LoogaSkyBodyPlacement.Placed ? GetPlacedView(body) : GetOrbitView(body));
            }
        }

        /// <summary>
        /// Returns the part of the sun disk that no body covers: 1 = all of it, 0 = a total eclipse.
        /// </summary>
        public float GetSunVisibility(Vector3 sunDirection, float sunAngularRadius)
        {
            float visibility = 1f;
            for (int index = 0; index < _views.Count; index++)
            {
                LoogaSkyBodyView view = _views[index];
                if (!view.Body.blocksSun || view.Body.look == LoogaSkyBodyLook.Arc) continue;

                // Vector3.Angle has no precision for small angles, atan2 has.
                float separation = Mathf.Atan2(Vector3.Cross(view.Direction, sunDirection).magnitude,
                    Vector3.Dot(view.Direction, sunDirection));
                visibility *= 1f - GetCoveredShare(sunAngularRadius, view.AngularRadius, separation);
            }

            return visibility;
        }

        /// <summary>
        /// Returns the share of a disc that another disc covers. The values are the two radii and the distance of the
        /// centres.
        /// </summary>
        internal static float GetCoveredShare(float radius, float coverRadius, float separation)
        {
            if (separation >= radius + coverRadius) return 0f;
            if (separation <= coverRadius - radius) return 1f;
            if (separation <= radius - coverRadius) return coverRadius * coverRadius / (radius * radius);

            double r = radius;
            double c = coverRadius;
            double d = separation;
            double a = math.acos(math.clamp((d * d + r * r - c * c) / (2.0 * d * r), -1.0, 1.0));
            double b = math.acos(math.clamp((d * d + c * c - r * r) / (2.0 * d * c), -1.0, 1.0));
            double kite = 0.5 * math.sqrt(math.max(0.0, (r + c - d) * (d + r - c) * (d - r + c) * (d + r + c)));
            return (float)math.saturate((r * r * a + c * c * b - kite) / (math.PI_DBL * r * r));
        }

        #region Observer
        // Sets the world axes of the observer. The local noon direction points to the sun at 12:00, whatever the orbits do.
        private void SetObserver()
        {
            double3 axis = North;
            double3 toSun = new double3(1.0, 0.0, 0.0);
            _observerPosition = double3.zero;
            bool sameSide = false;
            if (_observer != null)
            {
                LoogaSkyBody parent = _profile.FindBody(_observer.parentId);
                sameSide = _observer.sameSideToParent && parent != null && parent != _sun;
                axis = sameSide ? GetOrbitNormal(_observer) : GetAxis(_observer);
                // With the same side to the parent, the orbit angle follows from the hour. The parent stands in for the
                // observer for the sun direction: the sun is much farther away.
                _observerPosition = GetPosition(sameSide ? parent : _observer, 0);
                if (_sun != null) toSun = math.normalizesafe(GetPosition(_sun, 0) - _observerPosition, toSun);
            }

            double3 noon = math.normalizesafe(toSun - axis * math.dot(toSun, axis), GetPerpendicular(axis));
            double3 afternoon = math.cross(axis, noon);
            if (sameSide)
            {
                double angle = _hourAngle - math.radians((double)_observer.parentHourAngle);
                _observerPosition -= _observer.distanceKm * (math.cos(angle) * noon + math.sin(angle) * afternoon);
                // The exact sun direction from the real place.
                if (_sun != null) toSun = math.normalizesafe(GetPosition(_sun, 0) - _observerPosition, toSun);
            }

            // The ground turns to the east: the local meridian is the noon meridian turned by the hour angle.
            double3 meridian = math.cos(_hourAngle) * noon + math.sin(_hourAngle) * afternoon;
            double latitude = math.radians(90.0 - _profile.NoonElevation);
            _up = math.sin(latitude) * axis + math.cos(latitude) * meridian;
            _north = math.cos(latitude) * axis - math.sin(latitude) * meridian;
            _east = math.cross(axis, meridian);
            SunDirection = ToWorld(toSun);
            StarRotation = new Matrix4x4(ToWorld(new double3(1.0, 0.0, 0.0)), ToWorld(new double3(0.0, 1.0, 0.0)),
                ToWorld(new double3(0.0, 0.0, 1.0)), new Vector4(0f, 0f, 0f, 1f));
        }

        private Vector3 ToWorld(double3 direction)
        {
            double east = math.dot(direction, _east);
            double north = math.dot(direction, _north);
            // At 12:00 the sun is in the south of the orbit frame. The profile can turn this to any compass direction.
            math.sincos(math.radians(_profile.NoonAzimuth - 180.0), out double sin, out double cos);
            return new Vector3((float)(east * cos + north * sin), (float)math.dot(direction, _up),
                (float)(north * cos - east * sin));
        }
        #endregion

        #region Orbits
        // Place of a body in orbit space, in km. A body without a parent is at the centre.
        private double3 GetPosition(LoogaSkyBody body, int depth)
        {
            LoogaSkyBody parent = _profile.FindBody(body.parentId);
            if (parent == null || parent == body || depth >= MaxDepth) return double3.zero;

            return GetPosition(parent, depth + 1) + GetOrbitOffset(body, _time);
        }

        /// <summary>Returns the place of a body from its parent at a time in days, in km.</summary>
        internal static double3 GetOrbitOffset(LoogaSkyBody body, double time)
        {
            double turns = time / math.max(body.periodDays, 1e-4) + body.startAngle / 360.0;
            double meanAnomaly = (turns - math.floor(turns)) * 2.0 * math.PI_DBL;
            double eccentricity = body.eccentricity;
            // Kepler equation, Newton steps.
            double anomaly = meanAnomaly + eccentricity * math.sin(meanAnomaly);
            for (int step = 0; step < KeplerSteps; step++)
            {
                anomaly -= (anomaly - eccentricity * math.sin(anomaly) - meanAnomaly) / (1.0 - eccentricity * math.cos(anomaly));
            }

            double x = body.distanceKm * (math.cos(anomaly) - eccentricity);
            double y = body.distanceKm * math.sqrt(1.0 - eccentricity * eccentricity) * math.sin(anomaly);
            GetOrbitAxes(body, out double3 major, out double3 minor);
            return x * major + y * minor;
        }

        private static void GetOrbitAxes(LoogaSkyBody body, out double3 major, out double3 minor)
        {
            math.sincos(math.radians((double)body.ascendingNode), out double sinNode, out double cosNode);
            math.sincos(math.radians((double)body.inclination), out double sinTilt, out double cosTilt);
            math.sincos(math.radians((double)body.periapsis), out double sinPeriapsis, out double cosPeriapsis);
            var node = new double3(cosNode, sinNode, 0.0);
            var across = new double3(-sinNode * cosTilt, cosNode * cosTilt, sinTilt);
            major = cosPeriapsis * node + sinPeriapsis * across;
            minor = cosPeriapsis * across - sinPeriapsis * node;
        }

        private static double3 GetOrbitNormal(LoogaSkyBody body)
        {
            GetOrbitAxes(body, out double3 major, out double3 minor);
            return math.cross(major, minor);
        }

        private static double3 GetAxis(LoogaSkyBody body)
        {
            math.sincos(math.radians((double)body.axisTilt), out double sinTilt, out double cosTilt);
            math.sincos(math.radians((double)body.axisDirection), out double sin, out double cos);
            return new double3(sinTilt * cos, sinTilt * sin, cosTilt);
        }

        private static double3 GetPerpendicular(double3 axis)
        {
            double3 other = math.abs(axis.x) < 0.9 ? new double3(1.0, 0.0, 0.0) : new double3(0.0, 1.0, 0.0);
            return math.normalize(math.cross(math.cross(axis, other), axis));
        }
        #endregion

        #region Views
        private LoogaSkyBodyView GetOrbitView(LoogaSkyBody body)
        {
            double3 position = GetPosition(body, 0);
            double3 offset = position - _observerPosition;
            double distance = math.max(math.length(offset), 1e-3);
            double3 axis = GetAxis(body);
            double3 reference = GetPerpendicular(axis);
            double spin = GetSpinAngle(body);
            double3 meridian = math.cos(spin) * reference + math.sin(spin) * math.cross(axis, reference);
            Vector3 light = _sun != null ? ToWorld(math.normalizesafe(GetPosition(_sun, 0) - position)) : Vector3.zero;
            return new LoogaSkyBodyView
            {
                Body = body,
                Direction = ToWorld(offset / distance),
                AngularRadius = (float)math.asin(math.min(body.radiusKm / distance, 0.99)),
                Distance = distance,
                LightDirection = light,
                Axis = ToWorld(axis),
                Meridian = ToWorld(meridian)
            };
        }

        private LoogaSkyBodyView GetPlacedView(LoogaSkyBody body)
        {
            Quaternion facing = Quaternion.Euler(-body.elevation, body.azimuth, 0f);
            Vector3 direction = facing * Vector3.forward;
            // The pole is the sky up direction at the body, rolled around the view direction.
            Vector3 axis = facing * Quaternion.Euler(0f, 0f, body.roll) * Vector3.up;
            // The middle of the surface map faces the viewer.
            Vector3 meridian = -direction;
            if (body.look == LoogaSkyBodyLook.Planet && body.lean != 0f)
            {
                float lean = body.lean * Mathf.Deg2Rad;
                Vector3 upright = axis;
                axis = Mathf.Cos(lean) * upright - Mathf.Sin(lean) * direction;
                meridian = -Mathf.Cos(lean) * direction - Mathf.Sin(lean) * upright;
            }

            float spin = (float)GetSpinAngle(body);
            if (spin != 0f) meridian = Mathf.Cos(spin) * meridian + Mathf.Sin(spin) * Vector3.Cross(meridian, axis);
            float radius = body.angularRadius * Mathf.Deg2Rad;
            return new LoogaSkyBodyView
            {
                Body = body,
                Direction = direction,
                AngularRadius = radius,
                Distance = body.radiusKm / math.sin(radius),
                Axis = axis,
                Meridian = meridian
            };
        }

        private double GetSpinAngle(LoogaSkyBody body)
        {
            if (body.spinHours == 0f) return 0.0;

            double turns = _time * LoogaSkyProfile.HoursPerDay / body.spinHours;
            return (turns - math.floor(turns)) * 2.0 * math.PI_DBL;
        }

        private void InsertByDistance(LoogaSkyBodyView view)
        {
            int index = 0;
            while (index < _views.Count && _views[index].Distance >= view.Distance) index++;
            _views.Insert(index, view);
        }

        private static LoogaSkyBody FindSun(LoogaSkyProfile profile)
        {
            for (int index = 0; index < profile.Bodies.Count; index++)
            {
                LoogaSkyBody body = profile.Bodies[index];
                if (body != null && body.enabled && body.look == LoogaSkyBodyLook.Sun) return body;
            }

            return null;
        }
        #endregion
    }
}
