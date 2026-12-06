using System;
using System.Reflection;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Moonlight.Tpk.Ui
{
    /// <summary>
    /// NUI members whose signature changed between the API the app is built against (Tizen.NET 8) and newer TVs:
    /// View.CornerRadius is a float there and a Vector4 on Tizen 9, and Shadow's constructor takes its arguments in
    /// another order. A direct call fails at run time with MissingMethodException, so these go through reflection
    /// and use whatever the TV's Tizen.NUI has.
    /// </summary>
    static class Compat
    {
        static readonly PropertyInfo CornerRadius = typeof(View).GetProperty("CornerRadius");
        static readonly PropertyInfo BoxShadow = typeof(View).GetProperty("BoxShadow");
        static readonly ConstructorInfo ShadowCtor = FindShadowCtor();
        static bool _logged;

        public static void SetCornerRadius(View v, float radius)
        {
            try
            {
                var type = CornerRadius?.PropertyType;
                if (type == typeof(float)) CornerRadius.SetValue(v, radius);
                else if (type == typeof(Vector4)) CornerRadius.SetValue(v, new Vector4(radius, radius, radius, radius));
            }
            catch (Exception e) { LogOnce("corner radius: " + e.GetType().Name); }
        }

        /// <summary>A shadow (blur, colour, offset, grown by extents); null removes it.</summary>
        public static void SetShadow(View v, float blur, Color color, Vector2 offset, Vector2 extents)
        {
            try
            {
                if (BoxShadow == null) return;
                if (color == null) { BoxShadow.SetValue(v, null); return; }
                if (ShadowCtor == null) return;
                var ps = ShadowCtor.GetParameters();
                var args = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    var p = ps[i];
                    if (p.ParameterType == typeof(float)) args[i] = blur;
                    else if (p.ParameterType == typeof(Color)) args[i] = color;
                    else if (p.ParameterType == typeof(Vector2)) args[i] = p.Name != null && p.Name.StartsWith("ext", StringComparison.OrdinalIgnoreCase) ? extents : offset;
                    else args[i] = p.HasDefaultValue ? p.DefaultValue : null;
                }
                BoxShadow.SetValue(v, ShadowCtor.Invoke(args));
            }
            catch (Exception e) { LogOnce("shadow: " + e.GetType().Name); }
        }

        public static void ClearShadow(View v) => SetShadow(v, 0, null, null, null);

        static ConstructorInfo FindShadowCtor()
        {
            ConstructorInfo best = null;
            foreach (var c in typeof(Shadow).GetConstructors())
            {
                var ps = c.GetParameters();
                bool ok = ps.Length >= 2;
                foreach (var p in ps)
                    ok &= p.ParameterType == typeof(float) || p.ParameterType == typeof(Color) || p.ParameterType == typeof(Vector2);
                if (ok && (best == null || ps.Length > best.GetParameters().Length)) best = c;
            }
            return best;
        }

        static void LogOnce(string what)
        {
            if (_logged) return;
            _logged = true;
            Moonlight.Core.Log.Warn("ui compat: " + what);
        }
    }
}
