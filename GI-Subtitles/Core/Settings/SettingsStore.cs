namespace GI_Subtitles.Core.Settings
{
    // Missing keys return the fallback. Set persists the value immediately.
    public interface ISettingsStore
    {
        T Get<T>(string key, T fallback);
        void Set<T>(string key, T value);
        void SetDeferred<T>(string key, T value) => Set(key, value);
    }

    public sealed class ConfigSettingsStore : ISettingsStore
    {
        public static ConfigSettingsStore Instance { get; } = new();

        private ConfigSettingsStore() { }

        public T Get<T>(string key, T fallback) => Config.Config.Get(key, fallback);

        public void Set<T>(string key, T value) => Config.Config.Set(key, value);
        public void SetDeferred<T>(string key, T value) => Config.Config.SetDeferred(key, value);
    }
}
