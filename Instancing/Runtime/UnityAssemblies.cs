using System.Collections.Generic;
using System.Reflection;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// The assemblies that Unity has loaded. Unity 6.7 warns that AppDomain.GetAssemblies can also return assemblies that
    /// are already unloaded, and gives CurrentAssemblies for this. Before Unity 6.7 there is only the AppDomain list.
    /// </summary>
    public static class UnityAssemblies
    {
        public static IEnumerable<Assembly> Loaded()
        {
#if UNITY_6000_7_OR_NEWER
            return UnityEngine.Assemblies.CurrentAssemblies.GetLoadedAssemblies();
#else
            return System.AppDomain.CurrentDomain.GetAssemblies();
#endif
        }
    }
}
