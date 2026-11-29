using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Zentwik.Core.Serialization;

namespace Zentwik.Core.Helpers
{
    public static class JsonFile
    {
        public static T? Read<T>(string path, JsonTypeInfo<T> typeInfo) where T : class
        {
            if (!File.Exists(path))
                return null;
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize(json, typeInfo);
        }

        public static T? Read<T>(string path) where T : class
        {
            if (!File.Exists(path))
                return null;
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<T>(json, AppJsonContext.Options);
        }

        public static void Write<T>(string path, T value, JsonTypeInfo<T> typeInfo)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(value, typeInfo));
            File.Move(temp, path, overwrite: true);
        }

        public static void Write<T>(string path, T value)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(value, AppJsonContext.Options));
            File.Move(temp, path, overwrite: true);
        }
    }
}
