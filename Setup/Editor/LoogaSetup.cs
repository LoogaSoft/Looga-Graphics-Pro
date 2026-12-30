using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Setup.Editor
{
    /// <summary>
    /// Checks and sets up a project for the installed Looga packages. The window shows it (Window > LoogaSoft > Setup). A script
    /// can call <see cref="ApplyAll"/> to set up a project without the window.
    /// </summary>
    public static class LoogaSetup
    {
        private const string ShownKey = "LoogaSoft.Setup.Shown";

        private static LoogaSetupItem[] s_Items;

        /// <summary>
        /// False while the editor on Windows does not use Direct3D 12. The renderer features need it: with Direct3D 11 they can
        /// stop the graphics driver. The items of the renderer and of the scene wait for the restart.
        /// </summary>
        public static bool CanDraw => Application.platform != RuntimePlatform.WindowsEditor ||
            SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12;

        /// <summary>All items in the order of the setup.</summary>
        public static IReadOnlyList<LoogaSetupItem> Items => s_Items ??= TypeCache.GetTypesDerivedFrom<LoogaSetupProvider>()
            .Where(type => !type.IsAbstract)
            .SelectMany(type => ((LoogaSetupProvider)Activator.CreateInstance(type)).CreateItems())
            .OrderBy(item => item.Section).ThenBy(item => item.Order).ToArray();

        /// <summary>The items that <see cref="ApplyAll"/> changes now.</summary>
        public static List<LoogaSetupItem> FindMissing(params LoogaSetupSection[] sections)
        {
            var target = new LoogaSetupTarget();
            return Items.Where(item => IsIn(item, sections) && item.Check(target).State == LoogaSetupState.Missing).ToList();
        }

        /// <summary>
        /// Does all missing items of the sections (all sections when there is none). It keeps the choices of the project. An
        /// item that fails gives an error and does not stop the others. Without Direct3D 12 it does only the items of the project:
        /// call it again after the restart of the editor (<see cref="CanDraw"/>).
        /// </summary>
        /// <returns>The number of items that it did.</returns>
        public static int ApplyAll(params LoogaSetupSection[] sections)
        {
            Undo.SetCurrentGroupName("Looga Setup");
            int group = Undo.GetCurrentGroup();
            int count = 0;
            foreach (LoogaSetupItem item in Items.Where(item => IsIn(item, sections)))
            {
                // An earlier item can make this one possible, for example a new URP asset.
                if (item.Check(new LoogaSetupTarget()).State == LoogaSetupState.Missing && Apply(item)) count++;
            }
            Undo.CollapseUndoOperations(group);
            return count;
        }

        /// <summary>Does one item, also when it replaces a choice of the project.</summary>
        /// <returns>False when the item failed.</returns>
        public static bool Apply(LoogaSetupItem item)
        {
            try
            {
                item.Apply(new LoogaSetupTarget());
                return true;
            }
            catch (Exception exception)
            {
                Debug.LogError($"Looga Setup could not do this item: {item.Name}.");
                Debug.LogException(exception);
                return false;
            }
        }

        private static bool IsIn(LoogaSetupItem item, LoogaSetupSection[] sections)
        {
            return sections.Length == 0 || sections.Contains(item.Section);
        }

        /// <summary>Opens the window again after the next start of the editor, when something is still missing.</summary>
        internal static void ShowAfterRestart()
        {
            EditorUserSettings.SetConfigValue(ShownKey, string.Empty);
        }

        // Opens the window one time for each project, and only when the project is not ready. Later reloads read one value.
        [InitializeOnLoadMethod]
        private static void OpenForNewProject()
        {
            if (Application.isBatchMode || !string.IsNullOrEmpty(EditorUserSettings.GetConfigValue(ShownKey))) return;

            EditorApplication.delayCall += () =>
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode) return;

                EditorUserSettings.SetConfigValue(ShownKey, "1");
                if (FindMissing(LoogaSetupSection.Project, LoogaSetupSection.Renderer).Count > 0) LoogaSetupWindow.Open();
            };
        }
    }
}
