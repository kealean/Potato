using HarmonyLib;

namespace Potato;

public interface IPotatoModule
{
    string Id { get; }
    bool IsEnabled(PotatoSettings settings);
    void Apply(HarmonyLib.Harmony harmony, PotatoContext ctx);
    void OnResetCaches();
}
