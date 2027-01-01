using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Win32;
using PortableKit.Common;

namespace PortableKit.Launcher
{
    /// <summary>
    /// 注册表事务：进入时拍快照，退出时按差异回滚。
    ///
    /// 【为什么不用 RegOverridePredefKey】
    /// 实测确认：该重定向不会被 CreateProcess 启动的子进程继承。
    /// 主程序写 HKCU 会被隔离，但它拉起的子 exe 会直接写真实注册表 —— 隔离是假的。
    /// 所以改用「快照 + 差异回滚」，对整个进程树都成立，且不依赖注入。
    /// </summary>
    public class RegJournal
    {
        class Op
        {
            public enum Kind { ValueWritten, ValueDeleted, KeyCreated, KeyDeleted }
            public Kind Type;
            public string Root;
            public string SubKey;
            public string ValueName;
            public object Value;
            public RegistryValueKind ValueKind;
            public bool Existed;
            /// <summary>写入前，该子键本身是否已经存在。用于决定回滚时是否删除空键。</summary>
            public bool KeyExisted;
        }

        readonly List<Op> _ops = new List<Op>();
        readonly object _lock = new object();
        readonly List<string> _watchedRoots = new List<string>();

        public int OpCount { get { lock (_lock) return _ops.Count; } }

        string _stateFile;
        /// <summary>崩溃后的恢复日志路径。</summary>
        public string StateFile { get { return _stateFile; } set { _stateFile = value; } }

        /// <summary>
        /// 记录一次"即将写入"操作，写入前的原值会被保存。
        /// </summary>
        public void RecordWrite(string hive, string subKey, string valueName, object newValue, RegistryValueKind kind)
        {
            lock (_lock)
            {
                var op = new Op
                {
                    Type = Op.Kind.ValueWritten,
                    Root = hive,
                    SubKey = subKey,
                    ValueName = valueName,
                    Value = newValue,
                    ValueKind = kind
                };
                try
                {
                    using (var k = OpenBase(hive).OpenSubKey(subKey))
                    {
                        if (k != null)
                        {
                            string actual = FindValueName(k, valueName);
                            op.Existed = actual != null;
                            if (op.Existed)
                            {
                                op.Value = k.GetValue(actual, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                                op.ValueKind = k.GetValueKind(actual);
                            }
                        }
                    }
                }
                catch { }
                // 保存的是旧值，新值由调用方写入
                var record = op;
                _ops.Add(record);
            }
        }

        /// <summary>
        /// 完整流程：先备份，再写，再记录。调用方无需关心顺序。
        /// </summary>
        public bool SafeSetValue(string hive, string subKey, string valueName, object value, RegistryValueKind kind)
        {
            var backup = new Op
            {
                Type = Op.Kind.ValueWritten,
                Root = hive,
                SubKey = subKey,
                ValueName = valueName,
                Value = value,
                ValueKind = kind
            };

            try
            {
                using (var baseKey = OpenBase(hive))
                {
                    if (baseKey == null) return false;
                    using (var k = baseKey.OpenSubKey(subKey))
                    {
                        // 记录子键是否已存在：不存在则说明是我们创建的，回滚时要删干净
                        backup.KeyExisted = (k != null);
                        string actual = k != null ? FindValueName(k, valueName) : null;
                        if (actual != null)
                        {
                            backup.Existed = true;
                            backup.Value = k.GetValue(actual, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                            backup.ValueKind = k.GetValueKind(actual);
                        }
                    }

                    lock (_lock) _ops.Add(backup);
                    Persist();

                    using (var wk = baseKey.CreateSubKey(subKey))
                    {
                        if (wk == null) return false;
                        wk.SetValue(valueName, value, kind);
                    }
                    return true;
                }
            }
            catch { return false; }
        }

        /// <summary>
        /// 按记录的逆序回滚。幂等，可重复调用。
        /// 除了还原值，还要删掉"由我们创建、回滚后变空"的子键，否则会留下空壳键。
        /// </summary>
        public int Rollback()
        {
            int restored = 0;
            List<Op> snapshot;
            lock (_lock) { snapshot = new List<Op>(_ops); }

            // 逐条还原
            for (int i = snapshot.Count - 1; i >= 0; i--)
            {
                var op = snapshot[i];
                try
                {
                    using (var baseKey = OpenBase(op.Root))
                    {
                        if (baseKey == null) continue;
                        if (op.Existed)
                        {
                            using (var k = baseKey.CreateSubKey(op.SubKey))
                            {
                                if (k != null)
                                {
                                    k.SetValue(op.ValueName, op.Value, op.ValueKind);
                                    restored++;
                                }
                            }
                        }
                        else
                        {
                            using (var k = baseKey.OpenSubKey(op.SubKey, true))
                            {
                                string actual = k != null ? FindValueName(k, op.ValueName) : null;
                                if (actual != null)
                                {
                                    k.DeleteValue(actual, false);
                                    restored++;
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            // 第二轮：清理由我们创建、现在已空的子键（含其同样由本次创建的祖先键，深路径优先）
            var createdSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var op in snapshot)
            {
                if (op.SubKey == null) continue;
                string keyId = op.Root + "|" + op.SubKey;
                if (op.KeyExisted) existedKeys.Add(keyId);
                else createdSet.Add(keyId);
            }
            // 父键若也是本次顺带创建（原本不存在且未在 existedKeys 中），一并尝试清理（先收集到临时列表再合并）
            var toAdd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in createdSet)
            {
                int bar = id.IndexOf('|');
                string root = id.Substring(0, bar);
                string sub = id.Substring(bar + 1);
                while (sub.Length > 0)
                {
                    int cut = sub.LastIndexOf('\\');
                    if (cut <= 0) break;
                    sub = sub.Substring(0, cut);
                    string pid = root + "|" + sub;
                    if (existedKeys.Contains(pid) || createdSet.Contains(pid)) break; // 原本就存在的父键绝不动
                    toAdd.Add(pid);
                }
            }
            foreach (var id in toAdd) createdSet.Add(id);
            var created = new List<string>(createdSet);
            created.Sort((a, b) => b.Length.CompareTo(a.Length)); // 深的先删
            foreach (var item in created)
            {
                var parts = item.Split('|');
                if (parts.Length < 2) continue;
                TryDeleteEmptyKey(parts[0], parts[1]);
            }

            lock (_lock) { _ops.Clear(); }
            // 只有本次事务确实持有快照时才清理日志；空事务（如 dryrun）绝不动可能遗留的旧日志
            if (snapshot.Count > 0)
                try { if (!string.IsNullOrEmpty(_stateFile) && File.Exists(_stateFile)) File.Delete(_stateFile); } catch { }
            return restored;
        }

        /// <summary>
        /// 只有当键里既没有子键也没有值时才删除，绝不误删别人的东西。
        /// </summary>
        static void TryDeleteEmptyKey(string hive, string subKey)
        {
            try
            {
                using (var baseKey = OpenBase(hive))
                {
                    if (baseKey == null) return;
                    using (var k = baseKey.OpenSubKey(subKey, true))
                    {
                        if (k == null) return;
                        if (k.SubKeyCount > 0) return;
                        if (k.ValueCount > 0) return;
                        k.Close();
                        baseKey.DeleteSubKey(subKey, false);
                    }
                }
            }
            catch { }
        }

        static RegistryKey OpenBase(string hive)
        {
            if (string.Equals(hive, "HKCU", StringComparison.OrdinalIgnoreCase)) return Registry.CurrentUser;
            if (string.Equals(hive, "HKLM", StringComparison.OrdinalIgnoreCase)) return Registry.LocalMachine;
            return null;
        }

        static string FindValueName(RegistryKey k, string valueName)
        {
            if (k == null) return null;
            foreach (var n in k.GetValueNames())
                if (string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase)) return n;
            return null;
        }

        void Persist()
        {
            if (string.IsNullOrEmpty(_stateFile)) return;
            try
            {
                using (var sw = new StreamWriter(_stateFile, false, new UTF8Encoding(false)))
                {
                    lock (_lock)
                    {
                        foreach (var op in _ops)
                            sw.WriteLine(op.Root + "\t" + op.SubKey + "\t" + (op.ValueName ?? "") + "\t" +
                                         (op.Existed ? "1" : "0") + "\t" + (op.KeyExisted ? "1" : "0") + "\t" +
                                         (int)op.ValueKind + "\t" + SerializeValue(op.Value));
                    }
                }
            }
            catch { }
        }

        static string SerializeValue(object v)
        {
            if (v is byte[]) return "b\t" + Convert.ToBase64String((byte[])v);
            if (v is string[])
            {
                var arr = (string[])v;
                var enc = new string[arr.Length];
                for (int i = 0; i < arr.Length; i++)
                    enc[i] = Convert.ToBase64String(Encoding.UTF8.GetBytes(arr[i] ?? ""));
                return "m\t" + string.Join(",", enc);
            }
            if (v is int) return "i\t" + ((int)v).ToString(CultureInfo.InvariantCulture);
            if (v is long) return "l\t" + ((long)v).ToString(CultureInfo.InvariantCulture);
            return "s\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(Convert.ToString(v ?? "") ?? ""));
        }

        /// <summary>从 StateFile 加载已持久化的完整快照（供双开后续实例复用原始备份，避免把新值 P 当原值备份）。</summary>
        public bool LoadPersisted()
        {
            try
            {
                if (string.IsNullOrEmpty(_stateFile) || !File.Exists(_stateFile)) return false;
                var loaded = new List<Op>();
                foreach (var line in File.ReadAllLines(_stateFile))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var p = line.Split('\t');
                    if (p.Length < 8) continue;
                    var op = new Op
                    {
                        Root = p[0],
                        SubKey = p[1],
                        ValueName = p[2],
                        Existed = p[3] == "1",
                        KeyExisted = p[4] == "1",
                        ValueKind = (RegistryValueKind)int.Parse(p[5], CultureInfo.InvariantCulture)
                    };
                    string data = p[7];
                    switch (p[6])
                    {
                        case "b": op.Value = Convert.FromBase64String(data); break;
                        case "m":
                        {
                            if (data.Length == 0) op.Value = new string[0];
                            else
                            {
                                var parts = data.Split(',');
                                var vals = new string[parts.Length];
                                for (int i = 0; i < parts.Length; i++)
                                    vals[i] = Encoding.UTF8.GetString(Convert.FromBase64String(parts[i]));
                                op.Value = vals;
                            }
                            break;
                        }
                        case "i": op.Value = int.Parse(data, CultureInfo.InvariantCulture); break;
                        case "l": op.Value = long.Parse(data, CultureInfo.InvariantCulture); break;
                        default:
                            op.Value = op.Existed ? Encoding.UTF8.GetString(Convert.FromBase64String(data)) : null;
                            break;
                    }
                    loaded.Add(op);
                }
                if (loaded.Count == 0) return false;
                lock (_lock) { _ops.Clear(); _ops.AddRange(loaded); }
                return true;
            }
            catch { return false; }
        }
    }
}
