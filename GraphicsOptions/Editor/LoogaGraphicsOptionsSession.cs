using System.Collections.Generic;
using UnityEditor;
using UnityEditorInternal;

namespace LoogaSoft.GraphicsOptions.Editor
{
    /// <summary>
    /// Keeps the chosen quality and option levels over script reloads, until the editor closes. A new editor session starts
    /// with the project settings.
    /// </summary>
    [InitializeOnLoad]
    internal static class LoogaGraphicsOptionsSession
    {
        private const string KeyPrefix = "LoogaSoft.GraphicsOptions.";
        private const string GroupKeyPrefix = KeyPrefix + "Group.";
        private const int NoQuality = -1;
        // The options that already got their saved level after this reload.
        private static readonly HashSet<string> s_restored = new();
        private static bool s_isRestoring;

        static LoogaGraphicsOptionsSession()
        {
            foreach (LoogaQualityGroup group in LoogaQualityGroup.All)
            {
                int level = SessionState.GetInt(GroupKeyPrefix + group.Id, NoQuality);
                if (level != NoQuality) LoogaGraphicsOptions.SetQuality(group, (LoogaQualityLevel)level);
            }
            LoogaGraphicsOptions.Changed += OnChanged;
            OnChanged();
            // The start quality, if the quality table could not load yet when the options registered.
            EditorApplication.delayCall += LoogaGraphicsOptions.ApplyLevels;
        }

        private static void OnChanged()
        {
            if (s_isRestoring) return;

            foreach (LoogaQualityGroup group in LoogaQualityGroup.All)
            {
                SessionState.SetInt(GroupKeyPrefix + group.Id, group.Level != null ? (int)group.Level : NoQuality);
            }
            s_isRestoring = true;
            try
            {
                // Options can register after this class, so each one restores when it first appears.
                foreach (LoogaGraphicsOption option in new List<LoogaGraphicsOption>(LoogaGraphicsOptions.Options))
                {
                    string key = KeyPrefix + option.Id;
                    if (s_restored.Add(option.Id))
                    {
                        int level = SessionState.GetInt(key, LoogaGraphicsOption.ProjectLevel);
                        if (level < option.Levels.Count) LoogaGraphicsOptions.SetLevel(option, level);
                    }
                    else
                    {
                        SessionState.SetInt(key, option.Level);
                    }
                }
            }
            finally
            {
                s_isRestoring = false;
            }
            InternalEditorUtility.RepaintAllViews();
        }
    }
}
