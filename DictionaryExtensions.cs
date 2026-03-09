using System.Collections.Generic;

namespace ToolboxExporter
{
    internal static class DictionaryExtensions
    {
        public static TValue GetValueOrDefault<TKey, TValue>(this IDictionary<TKey, TValue> dict, TKey key, TValue defaultValue)
        {
            if (dict == null) return defaultValue;
            return dict.TryGetValue(key, out TValue v) ? v : defaultValue;
        }
    }
}
