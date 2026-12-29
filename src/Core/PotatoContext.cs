#if UMM
using UnityModManagerNet;
#endif

namespace Potato;

public sealed class PotatoContext
{
#if UMM
    public UnityModManager.ModEntry Entry { get; }
#else
    public object Entry { get; }
#endif
    public PotatoSettings Settings { get; internal set; }
    public PatchRegistry Registry { get; } = new();

#if UMM
    internal PotatoContext(UnityModManager.ModEntry entry, PotatoSettings settings)
#else
    internal PotatoContext(object entry, PotatoSettings settings)
#endif
    {
        Entry = entry;
        Settings = settings;
    }
}
