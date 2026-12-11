namespace LoogaSoft.Instancing
{
    /// <summary>
    /// A scene component that keeps its bulk data in a SceneDataAsset instead of the scene file. The component keeps the
    /// data in its serialized fields while it differs from the asset (an unsaved change survives a domain reload), and
    /// leaves the fields empty once the asset holds the data.
    /// </summary>
    public interface ISceneDataOwner
    {
        /// <summary>The asset that holds the saved data, or null.</summary>
        SceneDataAsset SceneData { get; }

        /// <summary>True when the data must be written to the asset: it changed or no asset holds it yet.</summary>
        bool SceneDataChanged { get; }

        /// <summary>The current data as bytes for the asset.</summary>
        byte[] WriteSceneData();

        /// <summary>The asset now holds the data: use it and clear the changed state.</summary>
        void OnSceneDataSaved(SceneDataAsset asset);
    }
}
