using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace WarpIsh.Updates {
    internal sealed class StoredValue {
        public string name { get; set; }
        public string kind { get; set; }
        public string value { get; set; }
        public string[] list { get; set; }
    }
    internal sealed class StoredKey {
        public List<StoredValue> values { get; set; }
        public Dictionary<string, StoredKey> children { get; set; }
    }
    internal static class RegistrySnapshot {
        private static StoredKey Read(RegistryKey key) {
            var data = new StoredKey { values = new List<StoredValue>(), children = new Dictionary<string, StoredKey>() };
            foreach (string name in key.GetValueNames()) {
                var kind = key.GetValueKind(name);
                var entry = new StoredValue { name = name, kind = kind.ToString() };
                object value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (kind == RegistryValueKind.MultiString) entry.list = (string[])value;
                else if (kind == RegistryValueKind.Binary || kind == RegistryValueKind.None) entry.value = Convert.ToBase64String((byte[])value);
                else if (kind == RegistryValueKind.String || kind == RegistryValueKind.ExpandString
                    || kind == RegistryValueKind.DWord || kind == RegistryValueKind.QWord)
                    entry.value = Convert.ToString(value, CultureInfo.InvariantCulture);
                else throw new InvalidDataException("Unsupported registry value kind");
                data.values.Add(entry);
            }
            foreach (string name in key.GetSubKeyNames())
                using (RegistryKey child = key.OpenSubKey(name)) data.children.Add(name, Read(child));
            return data;
        }

        private static void Write(RegistryKey key, StoredKey data) {
            foreach (StoredValue entry in data.values) {
                RegistryValueKind kind;
                if (!Enum.TryParse(entry.kind, out kind)) throw new InvalidDataException("Invalid registry value kind");
                object value;
                switch (kind) {
                    case RegistryValueKind.MultiString: value = entry.list; break;
                    case RegistryValueKind.Binary: case RegistryValueKind.None: value = Convert.FromBase64String(entry.value); break;
                    case RegistryValueKind.DWord: value = Int32.Parse(entry.value, CultureInfo.InvariantCulture); break;
                    case RegistryValueKind.QWord: value = Int64.Parse(entry.value, CultureInfo.InvariantCulture); break;
                    case RegistryValueKind.String: case RegistryValueKind.ExpandString: value = entry.value; break;
                    default: throw new InvalidDataException("Invalid registry value kind");
                }
                key.SetValue(entry.name, value, kind);
            }
            foreach (var child in data.children) {
                if (String.IsNullOrEmpty(child.Key) || child.Key.Contains("\\") || child.Key.Contains("\0"))
                    throw new InvalidDataException("Invalid registry subkey");
                using (RegistryKey nested = key.CreateSubKey(child.Key)) Write(nested, child.Value);
            }
            key.Flush();
        }

        internal static void Capture(RegistryKey parent, string name, string path) {
            StoredKey data = null;
            if (parent != null) using (RegistryKey key = parent.OpenSubKey(name)) {
                if (key != null) data = Read(key);
            }
            DurableFile.Write(path, new JavaScriptSerializer().Serialize(data));
        }

        internal static void Restore(RegistryKey parent, string name, string path) {
            var data = new JavaScriptSerializer().Deserialize<StoredKey>(File.ReadAllText(path));
            parent.DeleteSubKeyTree(name, false);
            if (data != null) using (RegistryKey key = parent.CreateSubKey(name)) Write(key, data);
            parent.Flush();
        }
    }
}
