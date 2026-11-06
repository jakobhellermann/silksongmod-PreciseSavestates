using System;
using BepInEx;
using BepInEx.Bootstrap;

namespace PreciseSavestates.Source.ModInterop;

internal static class LoadstoneInterop {
    private const string LoadstoneModId = "io.github.jakobhellermann.loadstone";

    private static readonly Func<string, string, IDisposable>? scope;

    static LoadstoneInterop() {
        if (!IsModInstalled(LoadstoneModId, new("0.1.0"))) {
            return;
        }

        var api = GetPlugin(LoadstoneModId).GetType().Assembly
            .GetType("LoadstoneProfiler.Source.LoadstoneApi", true);
        scope = (Func<string, string, IDisposable>)Delegate.CreateDelegate(
            typeof(Func<string, string, IDisposable>),
            api,
            nameof(Scope));
    }

    public static IDisposable? Scope(string category, string name) => scope?.Invoke(category, name);

    public static Sequence Phases(string category) => new(category);

    public sealed class Sequence(string category) : IDisposable {
        private IDisposable? current;

        public void Dispose() {
            current?.Dispose();
            current = null;
        }

        public void Enter(string name) {
            current?.Dispose();
            current = Scope(category, name);
        }
    }

    #region Helpers

    private static BaseUnityPlugin GetPlugin(string id) => Chainloader.PluginInfos[id].Instance;

    private static bool IsModInstalled(string id, Version minVersion) {
        if (Chainloader.PluginInfos.TryGetValue(id, out var info)) {
            return info.Metadata.Version >= minVersion;
        }

        return false;
    }

    #endregion
}
