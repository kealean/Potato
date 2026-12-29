#if ML
using System.IO;
using MelonLoader;
using MelonLoader.Utils;

[assembly: MelonInfo(typeof(Potato.Loader), Potato.Info.Name, Potato.Info.Version, Potato.Info.Author)]
[assembly: MelonGame("7th Beat Games", "A Dance of Fire and Ice")]

namespace Potato;

public sealed class Loader : MelonMod
{
    public override void OnInitializeMelon() =>
        Main.InitializeML(Path.GetDirectoryName(typeof(Loader).Assembly.Location), Path.Combine(MelonEnvironment.UserDataDirectory, "Potato"));
    public override void OnUpdate() => Main.OnUpdateML();
    public override void OnDeinitializeMelon() => Main.ShutdownML();
}
#endif
