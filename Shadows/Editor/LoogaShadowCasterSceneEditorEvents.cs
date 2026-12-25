using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Shadows.Editor
{
    /// <summary>
    /// Redraws the shadows of the GPU caster scene's instances of a material when the material changes in the editor
    /// (for example its alpha clip, or a shadow pass option).
    /// </summary>
    [InitializeOnLoad]
    internal static class LoogaShadowCasterSceneEditorEvents
    {
        static LoogaShadowCasterSceneEditorEvents()
        {
            ObjectChangeEvents.changesPublished += OnChangesPublished;
        }

        private static void OnChangesPublished(ref ObjectChangeEventStream stream)
        {
            LoogaShadowCasterScene scene = LoogaShadowCasters.Scene;
            if (scene == null)
                return;

            for (int index = 0; index < stream.length; index++)
            {
                if (stream.GetEventType(index) != ObjectChangeKind.ChangeAssetObjectProperties)
                    continue;

                stream.GetChangeAssetObjectPropertiesEvent(index, out ChangeAssetObjectPropertiesEventArgs change);
                if (LoogaSoft.Instancing.EntityIdValues.ChangedObject(change) is Material material)
                {
                    scene.InvalidateMaterial(material);
                }
            }
        }
    }
}
