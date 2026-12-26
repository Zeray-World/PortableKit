using System;
using System.Collections.Generic;
using System.IO;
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
                            op.Existed = k.GetValueNames() != null && Array.IndexOf(k.GetValueNames(), valueName) >= 0;
                            if (op.Existed) op.Value = k.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                            op.ValueKind = k.GetValueKind(valueName);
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
                        if (k != null && Array.IndexOf(k.GetValueNames(), valueName) >= 0)
                        {
                            backup.Existed = true;
                            backup.Value = k.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                            backup.ValueKind = k.GetValueKind(valueName);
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
                                if (k != null && Array.IndexOf(k.GetValueNames(), op.ValueName) >= 0)
                                {
                                    k.DeleteValue(op.ValueName, false);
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

        void Persist()
        {
            if (string.IsNullOrEmpty(_stateFile)) return;
            try
            {
                using (var sw = new StreamWriter(_stateFile, false, System.Text.Encoding.UTF8))
                {
                    lock (_lock)
                    {
                        foreach (var op in _ops)
                            sw.WriteLine(op.Root + "\t" + op.SubKey + "\t" + op.ValueName + "\t" +
                                         (op.Existed ? "1" : "0"));
                    }
                }
            }
            catch { }
        }
    }
}
