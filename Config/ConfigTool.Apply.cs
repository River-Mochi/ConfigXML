// <copyright file="ConfigTool.Apply.cs" company="River-Mochi">
// Copyright (c) 2026 River-Mochi. All rights reserved.
// Licensed under the MIT License. You may not use this file except in compliance with this License.
// See LICENSE file in the project root for full license information.
// This notice and the MIT License notice must be kept with
// all copies or substantial portions of this code.
// ================= </copyright> ======================

// Apply and validate configurations once, on demand.
namespace ConfigXML
{
    using Game.Prefabs;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Threading;
    using Unity.Entities;
    using UnityEngine;

    public static partial class ConfigTool
    {
        private static PrefabSystem? s_PrefabSystem;
        private static EntityManager s_EntityManager;
        private static World? s_World;
        private static int s_IsApplying;
        private static readonly Dictionary<(ComponentBase, string), OwnedField> s_Owned = new();

        internal static void ClearSession()
        {
            s_Owned.Clear();
            s_PrefabSystem = null;
            s_World = null;
        }

        public static void ReadAndApply(bool validateOnly = false)
        {
            if (!Mod.PrefabsReady || Interlocked.Exchange(ref s_IsApplying, 1) == 1)
            {
                return;
            }

            try
            {
                World? world = World.DefaultGameObjectInjectionWorld;
                if (world == null || !world.IsCreated)
                {
                    Mod.Warn("Config-XML: ECS world unavailable.");
                    return;
                }

                if (s_World != world)
                {
                    ClearSession();
                    s_World = world;
                }

                s_PrefabSystem = world.GetOrCreateSystemManaged<PrefabSystem>();
                s_EntityManager = world.EntityManager;

                bool vanilla = Mod.setting?.VanillaReset == true;
                bool custom = Mod.setting?.UseLocalConfig == true;
                string mode = vanilla ? "VANILLA" : custom ? "CUSTOM" : "PRESETS";
                string assetPath = Mod.GetAssetPathSafe();
                ConfigurationXml? config = vanilla ? new ConfigurationXml() :
                    custom ? ConfigToolXml.LoadLocalConfig(assetPath) : ConfigToolXml.LoadPresetConfig(assetPath);

                string directory = Path.Combine(Application.persistentDataPath, "ModsData", Mod.ModId);
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, validateOnly ? "Config_ScanReport.txt" : "Config_ApplyReport.txt");
                using StreamWriter report = new StreamWriter(path);
                report.WriteLine($"Config-XML {mode} | {(validateOnly ? "SCAN ONLY" : "APPLY")} | {DateTime.Now:O}");
                report.WriteLine("Missing DLC prefabs are normal. Managed-only values are not verified against ECS.");
                if (config == null)
                {
                    report.WriteLine("INVALID XML: previous live configuration retained.");
                    Mod.Warn("Config-XML: cannot load configuration; previous live values retained.");
                    return;
                }

                var desired = new Dictionary<(ComponentBase, string), TargetField>();
                var prefabIds = new HashSet<PrefabID>();
                int found = 0, missing = 0, invalid = 0;
                foreach (PrefabXml entry in config.Prefabs)
                {
                    PrefabID id = new PrefabID(entry.Type, entry.Name);
                    if (!prefabIds.Add(id))
                    {
                        report.WriteLine($"INVALID duplicate prefab: {entry}");
                        invalid++;
                        continue;
                    }

                    if (!s_PrefabSystem.TryGetPrefab(id, out PrefabBase prefab) ||
                        !s_PrefabSystem.TryGetEntity(prefab, out Entity entity))
                    {
                        report.WriteLine($"MISSING/NO_ENTITY {entry}");
                        missing++;
                        continue;
                    }

                    found++;
                    foreach (ComponentXml componentConfig in entry.Components)
                    {
                        ComponentBase? component = FindComponent(prefab, componentConfig.Name);
                        if (component == null)
                        {
                            report.WriteLine($"MISSING_COMPONENT {entry}/{componentConfig.Name}");
                            invalid++;
                            continue;
                        }

                        foreach (FieldXml field in componentConfig.Fields)
                        {
                            try
                            {
                                TargetField target = BuildTarget(prefab, entity, component, componentConfig.Name, field);
                                var key = (component, target.Name);
                                if (desired.ContainsKey(key))
                                {
                                    throw new InvalidDataException("Duplicate field.");
                                }

                                desired.Add(key, target);
                                s_Owned.TryGetValue(key, out OwnedField? owned);
                                report.WriteLine($"VALID {target.Label}: original={(owned != null ? owned.OriginalManaged : target.ReadManaged())} managed={target.ReadManaged()} requested={target.Requested}" +
                                    (target.ReadEcs != null ? $" ECS={target.ReadEcs()}" : " [managed only]"));
                            }
                            catch (Exception ex)
                            {
                                invalid++;
                                report.WriteLine($"INVALID {entry}/{componentConfig.Name}.{field.Name}: {ex.Message}");
                            }
                        }
                    }
                }

                report.WriteLine($"Validation: Prefabs={config.Prefabs.Count}, Found={found}, Missing={missing}, ValidFields={desired.Count}, Invalid={invalid}");
                if (validateOnly || invalid > 0)
                {
                    if (validateOnly)
                    {
                        foreach (var entry in s_Owned)
                        {
                            if (!desired.ContainsKey(entry.Key))
                            {
                                report.WriteLine($"PREVIOUS_OVERRIDE {entry.Value.Target.Label}: original={entry.Value.OriginalManaged}, last applied={entry.Value.LastManaged}");
                            }
                        }
                    }
                    report.WriteLine(validateOnly ? "Scan only: no changes applied." : "Apply aborted: previous live configuration retained.");
                    string summary = $"{Mod.ModTag} {mode} {(validateOnly ? "scan" : "apply aborted")}: Found={found}, Missing={missing}, Invalid={invalid}. See {path}";
                    if (invalid > 0)
                    {
                        Mod.Warn(summary);
                    }
                    else
                    {
                        Mod.Log(summary);
                    }
                    return;
                }

                int changed = 0, restored = 0, conflicts = 0, failed = 0;
                var groups = new Dictionary<ComponentBase, List<FieldEdit>>();
                var relinquished = new List<(ComponentBase, string)>();
                foreach (var entry in s_Owned)
                {
                    if (desired.ContainsKey(entry.Key))
                    {
                        continue;
                    }

                    OwnedField owned = entry.Value;
                    if (!IsCurrent(owned.Target))
                    {
                        report.WriteLine($"STALE {owned.Target.Label}: prefab replaced; no restoration.");
                        conflicts++;
                        relinquished.Add(entry.Key);
                        continue;
                    }

                    try
                    {
                        if (!owned.StillOwned())
                        {
                            report.WriteLine($"CONFLICT {owned.Target.Label}: preserve external values and restore only matching values.");
                            conflicts++;
                            if (owned.Target.ReadEcs == null)
                            {
                                relinquished.Add(entry.Key);
                                continue;
                            }
                        }

                        AddEdit(groups, new FieldEdit(owned.Target, owned, true));
                    }
                    catch (Exception ex)
                    {
                        report.WriteLine($"RESTORE_CHECK_FAILED {owned.Target.Label}: {ex.Message}");
                        failed++;
                    }
                }

                foreach (var entry in desired)
                {
                    TargetField target = entry.Value;
                    s_Owned.TryGetValue(entry.Key, out OwnedField? owned);
                    if (owned != null && (!IsCurrent(owned.Target) || owned.Target.Entity != target.Entity))
                    {
                        owned = null;
                    }

                    try
                    {
                        AddEdit(groups, new FieldEdit(target, owned, false));
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        report.WriteLine($"READ_FAILED {target.Label}: {ex.Message}");
                    }
                }

                // Preserve ownership after a failed read/write so a later reset can retry.
                foreach (var key in relinquished)
                {
                    s_Owned.Remove(key);
                }

                foreach (List<FieldEdit> group in groups.Values)
                {
                    try
                    {
                        ApplyGroup(group);
                        foreach (FieldEdit edit in group)
                        {
                            var key = (edit.Target.Component, edit.Target.Name);
                            if (edit.Restore)
                            {
                                s_Owned.Remove(key);
                                restored++;
                            }
                            else
                            {
                                if (!Equals(edit.BeforeManaged, edit.AfterManaged) || !Equals(edit.BeforeEcs, edit.AfterEcs))
                                {
                                    changed++;
                                }

                                if (Equals(edit.OriginalManaged, edit.AfterManaged) && Equals(edit.OriginalEcs, edit.AfterEcs))
                                {
                                    s_Owned.Remove(key);
                                }
                                else
                                {
                                    s_Owned[key] = new OwnedField(edit);
                                }
                            }

                            report.WriteLine($"{(edit.Restore ? "RESTORED" : "APPLIED")} {edit.Target.Label}: original={edit.OriginalManaged}, before={edit.BeforeManaged}, requested={edit.AfterManaged}, actual={edit.Target.ReadManaged()}" +
                                (edit.Target.ReadEcs != null ? $", ECS original={edit.OriginalEcs}, ECS requested={edit.AfterEcs}, ECS actual={edit.Target.ReadEcs()}" : " [managed only]"));
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        report.WriteLine($"APPLY_FAILED {group[0].Target.Label}: {ex.Message}");
                    }
                }

                report.WriteLine($"Summary: Changed={changed}, Restored={restored}, Conflicts={conflicts}, FailedGroups={failed}, OwnedFields={s_Owned.Count}");
                string result = $"{Mod.ModTag} {mode} apply: Found={found}, Missing={missing}, Changed={changed}, Restored={restored}, Conflicts={conflicts}, Failed={failed}. See {path}";
                if (failed > 0 || conflicts > 0)
                {
                    Mod.Warn(result);
                }
                else
                {
                    Mod.Log(result);
                }
            }
            catch (Exception ex)
            {
                Mod.Warn($"Config-XML apply failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref s_IsApplying, 0);
            }
        }

        private static void AddEdit(Dictionary<ComponentBase, List<FieldEdit>> groups, FieldEdit edit)
        {
            if (!groups.TryGetValue(edit.Target.Component, out List<FieldEdit> group))
            {
                group = new List<FieldEdit>();
                groups.Add(edit.Target.Component, group);
            }
            group.Add(edit);
        }

        private static bool IsCurrent(TargetField target)
        {
            return s_PrefabSystem != null && target.Component != null && target.Prefab != null &&
                s_PrefabSystem.TryGetEntity(target.Prefab, out Entity entity) &&
                entity == target.Entity && s_EntityManager.Exists(entity) &&
                (ReferenceEquals(target.Component, target.Prefab) ||
                    (target.Prefab.components != null && target.Prefab.components.Contains(target.Component)));
        }

        private static ComponentBase? FindComponent(PrefabBase prefab, string name)
        {
            string actual = name == "IndustrialProcess" ? "ProcessingCompany" : name;
            if (prefab.GetType().Name == actual)
            {
                return prefab;
            }
            if (prefab.components != null)
            {
                foreach (ComponentBase component in prefab.components)
                {
                    if (component != null && component.GetType().Name == actual)
                    {
                        return component;
                    }
                }
            }
            return null;
        }
    }
}
