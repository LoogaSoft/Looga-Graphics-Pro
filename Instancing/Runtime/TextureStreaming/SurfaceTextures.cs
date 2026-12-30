using System;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// The textures that repeat over large surfaces: ground, rock and moss. They are always near the camera, so they do not stream. A graphics
    /// option can keep their largest mips out of the graphics memory (<see cref="MipLimit"/>).
    /// </summary>
    /// <remarks>
    /// The textures are in a mipmap limit group of Unity. No other texture changes. To add a texture, choose the group as "Mipmap Limit Group" in
    /// its import settings, or call AddToGroup in the editor. The limit applies to the active quality level of Unity. Code that
    /// reads explicit mips must use <see cref="TextureStreaming.ResidentSize"/>.
    /// </remarks>
    public static class SurfaceTextures
    {
        /// <summary>The name of the mipmap limit group.</summary>
        public const string GroupName = "Looga Surfaces";

        /// <summary>Raised after a change of the limit. Pictures that contain these textures, such as stored ground pages, are old then.</summary>
        public static event Action MipLimitChanged;

        /// <summary>
        /// The number of largest mips that stay out of the graphics memory: 1 is half the width and height. 0: the full textures. Nothing
        /// happens in a project without the group.
        /// </summary>
        public static int MipLimit
        {
            // Unity keeps the limit over a script reload, so there is no second copy of it here.
            get => TextureMipmapLimitGroups.HasGroup(GroupName) ? QualitySettings.GetTextureMipmapLimitSettings(GroupName).limitBias : 0;
            set
            {
                int limit = Mathf.Max(value, 0);
                if (!TextureMipmapLimitGroups.HasGroup(GroupName) || limit == MipLimit) return;

                QualitySettings.SetTextureMipmapLimitSettings(GroupName, new TextureMipmapLimitSettings
                {
                    limitBiasMode = TextureMipmapLimitBiasMode.OffsetGlobalLimit, limitBias = limit
                });
                MipLimitChanged?.Invoke();
            }
        }

        // The project can be saved while a low quality is on. A new session and a built game start with the full textures.
#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void StartSession()
        {
            const string key = "LoogaSoft.SurfaceTextures.Started";
            if (UnityEditor.SessionState.GetBool(key, false)) return;

            UnityEditor.SessionState.SetBool(key, true);
            MipLimit = 0;
        }

        /// <summary>Editor only. Puts an array asset into the group, and makes the group when the project has none. Does not save the asset.</summary>
        public static void AddToGroup(Texture2DArray array)
        {
            RequireGroup();
            var data = new UnityEditor.SerializedObject(array);
            data.FindProperty("m_IgnoreMipmapLimit").boolValue = false;
            data.FindProperty("m_MipmapLimitGroupName").stringValue = GroupName;
            data.ApplyModifiedPropertiesWithoutUndo();
        }

        /// <summary>Editor only. Puts an imported texture into the group, and makes the group when the project has none. Does not import.</summary>
        public static void AddToGroup(UnityEditor.TextureImporter importer)
        {
            RequireGroup();
            importer.ignoreMipmapLimit = false;
            importer.mipmapLimitGroupName = GroupName;
        }

        private static void RequireGroup()
        {
            if (!TextureMipmapLimitGroups.HasGroup(GroupName)) TextureMipmapLimitGroups.CreateGroup(GroupName);
        }
#else
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void StartPlayer()
        {
            MipLimit = 0;
        }
#endif
    }
}
