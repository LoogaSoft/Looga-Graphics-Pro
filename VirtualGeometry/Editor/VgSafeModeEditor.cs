using UnityEditor;

namespace LoogaSoft.VirtualGeometry.Editor
{
    /// <summary>
    /// The editor side of <see cref="VgSafeMode"/>: a clean editor quit ends the start window, and an editor that starts in
    /// safe mode asks one time whether to turn virtual geometry back on.
    /// </summary>
    [InitializeOnLoad]
    internal static class VgSafeModeEditor
    {
        private const string MenuPath = "LoogaSoft/Graphics Pro/Virtual Geometry/Turn Safe Mode Off";
        // Set when this editor session asked, so a script reload does not ask again.
        private const string AskedKey = "LoogaSoft.VirtualGeometry.SafeModeAsked";

        static VgSafeModeEditor()
        {
            EditorApplication.quitting += VgSafeMode.CleanQuit;
            if (!VgSafeMode.Active || SessionState.GetBool(AskedKey, false)) return;

            SessionState.SetBool(AskedKey, true);
            EditorApplication.delayCall += Ask;
        }

        private static void Ask()
        {
            if (!VgSafeMode.Active) return;

            bool turnOn = EditorUtility.DisplayDialog("Looga Virtual Geometry: safe mode",
                VgSafeMode.Reason + "\n\nVirtual geometry is off, and its content draws as meshes. Turn it back on now? " +
                "If the same crash comes back, the next start is in safe mode again.\n\nLater: " + MenuPath + ".",
                "Turn back on", "Keep off");
            if (turnOn) TurnSafeModeOff();
        }

        [MenuItem(MenuPath)]
        private static void TurnSafeModeOff()
        {
            VgSafeMode.TurnBackOn();
            // The content loads again with virtual geometry.
            EditorUtility.RequestScriptReload();
        }

        [MenuItem(MenuPath, true)]
        private static bool TurnSafeModeOffValidate()
        {
            return VgSafeMode.Active;
        }
    }
}
