// <copyright file="ConfigTool.PatchReflection.cs" company="River-Mochi">
// Copyright (c) 2026 River-Mochi. All rights reserved.
// Licensed under the MIT License. You may not use this file except in compliance with this License.
// See LICENSE file in the project root for full license information.
// This notice and the MIT License notice must be kept with
// all copies or substantial portions of this code.
// ================= </copyright> ======================

// Validate fields and track session-local ownership of each override.
namespace ConfigXML
{
    using Game.Prefabs;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Reflection;
    using Unity.Entities;

    public static partial class ConfigTool
    {
        private sealed class TargetField
        {
            public PrefabBase Prefab = null!;
            public ComponentBase Component = null!;
            public Entity Entity;
            public string Name = string.Empty;
            public string Label => $"{Prefab.name}/{Component.GetType().Name}.{Name}";
            public object Requested = null!;
            public Func<object> ReadManaged = null!;
            public Action<object> WriteManaged = null!;
            public Func<object>? ReadEcs;
            public Action<object>? WriteEcs;
            public Action? Refresh;
        }

        private sealed class OwnedField
        {
            public readonly TargetField Target;
            public readonly object OriginalManaged;
            public readonly object? OriginalEcs;
            public readonly object LastManaged;
            public readonly object? LastEcs;

            public OwnedField(FieldEdit edit)
            {
                Target = edit.Target;
                OriginalManaged = edit.OriginalManaged;
                OriginalEcs = edit.OriginalEcs;
                LastManaged = edit.AfterManaged;
                LastEcs = edit.AfterEcs;
            }

            public bool StillOwned()
            {
                return Equals(Target.ReadManaged(), LastManaged) &&
                    Equals(Target.ReadEcs?.Invoke(), LastEcs);
            }
        }

        private sealed class FieldEdit
        {
            public readonly TargetField Target;
            public readonly bool Restore;
            public readonly object BeforeManaged;
            public readonly object? BeforeEcs;
            public readonly object OriginalManaged;
            public readonly object? OriginalEcs;
            public readonly object AfterManaged;
            public readonly object? AfterEcs;

            public FieldEdit(TargetField target, OwnedField? owned, bool restore)
            {
                Target = target;
                Restore = restore;
                BeforeManaged = target.ReadManaged();
                BeforeEcs = target.ReadEcs?.Invoke();

                // If another mod changed a value, treat that new value as the baseline
                // when the player explicitly reapplies this configuration.
                OriginalManaged = owned != null && Equals(BeforeManaged, owned.LastManaged) ? owned.OriginalManaged : BeforeManaged;
                OriginalEcs = owned != null && Equals(BeforeEcs, owned.LastEcs) ? owned.OriginalEcs : BeforeEcs;
                AfterManaged = restore ? OriginalManaged : target.Requested;
                AfterEcs = target.ReadEcs == null ? null : restore ? OriginalEcs : target.Requested;
            }
        }

        private static TargetField BuildTarget(PrefabBase prefab, Entity entity, ComponentBase component, string componentName, FieldXml fieldConfig)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var target = new TargetField { Prefab = prefab, Component = component, Entity = entity, Name = fieldConfig.Name };
            Type type = component.GetType();
            Type fieldType;
            if (componentName == "IndustrialProcess" && component is ProcessingCompany processing)
            {
                target.Name = "process." + fieldConfig.Name;
                if (fieldConfig.Name == "m_MaxWorkersPerCell")
                {
                    fieldType = typeof(float);
                    target.ReadManaged = () => processing.process.m_MaxWorkersPerCell;
                    target.WriteManaged = value => processing.process.m_MaxWorkersPerCell = (float)value;
                }
                else if (fieldConfig.Name == "m_Output.m_Amount")
                {
                    fieldType = typeof(int);
                    target.ReadManaged = () => processing.process.m_Output.m_Amount;
                    target.WriteManaged = value => processing.process.m_Output.m_Amount = (int)value;
                }
                else
                {
                    throw new InvalidDataException("Unsupported IndustrialProcess field.");
                }
            }
            else
            {
                FieldInfo field = type.GetField(fieldConfig.Name, flags) ??
                    throw new InvalidDataException("Field not found.");
                if (field.IsInitOnly || field.IsLiteral)
                {
                    throw new InvalidDataException("Read-only field.");
                }
                fieldType = field.FieldType;
                target.ReadManaged = () => field.GetValue(component)!;
                target.WriteManaged = value => field.SetValue(component, value);
            }

            target.Requested = ParseValue(fieldType, fieldConfig);
            if (component is Workplace && fieldConfig.Name == "m_Workplaces" && (int)target.Requested <= 0)
            {
                throw new InvalidDataException("Workplaces must be positive.");
            }
            if (component is Workplace && fieldConfig.Name == "m_MinimumWorkersLimit" && (int)target.Requested < 0)
            {
                throw new InvalidDataException("Minimum workers cannot be negative.");
            }
            if (component is DeathcareFacility && fieldConfig.Name == "m_ProcessingRate" && (float)target.Requested < 0f)
            {
                throw new InvalidDataException("Processing rate cannot be negative.");
            }

            if (!TryBindEcs(target))
            {
                MethodInfo? init = type.GetMethod("Initialize", flags);
                MethodInfo? late = type.GetMethod("LateInitialize", flags);
                bool hasInit = init?.DeclaringType == type;
                bool hasLate = late?.DeclaringType == type;
                if (hasInit == hasLate)
                {
                    throw new InvalidDataException("No single safe initialization hook; not modified.");
                }

                target.Refresh = hasInit
                    ? (Action)(() => component.Initialize(s_EntityManager, entity))
                    : () => component.LateInitialize(s_EntityManager, entity);
            }

            // Ensure both values are readable before any writes.
            _ = target.ReadManaged();
            _ = target.ReadEcs?.Invoke();
            return target;
        }

        private static object ParseValue(Type type, FieldXml field)
        {
            // Legacy Config.xml files may contain both numeric attributes.
            // Match the actual prefab field type, as the original parser did.
            if (type == typeof(float))
            {
                if (!field.ValueFloatSpecified || !field.ValueFloat.HasValue)
                {
                    throw new InvalidDataException("Expected valueFloat.");
                }
                float value = field.ValueFloat.Value;
                if (float.IsNaN(value) || float.IsInfinity(value))
                {
                    throw new InvalidDataException("Non-finite float.");
                }
                return value;
            }

            if (!field.ValueIntSpecified || !field.ValueInt.HasValue)
            {
                throw new InvalidDataException("Expected valueInt.");
            }

            int raw = field.ValueInt.Value;
            if (type == typeof(int)) return raw;
            if (type == typeof(uint)) return checked((uint)raw);
            if (type == typeof(short)) return checked((short)raw);
            if (type == typeof(byte)) return checked((byte)raw);
            if (type.IsEnum)
            {
                object value = Enum.ToObject(type, Convert.ChangeType(raw, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture));
                if (Enum.IsDefined(type, value))
                {
                    return value;
                }
                if (type.IsDefined(typeof(FlagsAttribute), false))
                {
                    long mask = 0;
                    foreach (object item in Enum.GetValues(type))
                    {
                        mask |= Convert.ToInt64(item, CultureInfo.InvariantCulture);
                    }
                    if ((Convert.ToInt64(value, CultureInfo.InvariantCulture) & ~mask) == 0)
                    {
                        return value;
                    }
                }
                throw new InvalidDataException("Invalid enum value.");
            }
            throw new InvalidDataException($"Unsupported type {type.Name}.");
        }

        private static void ApplyGroup(List<FieldEdit> group)
        {
            Action? refresh = null;
            bool changed = false;
            // All fields are validated before any component writes.
            foreach (FieldEdit edit in group)
            {
                if (!IsCurrent(edit.Target))
                {
                    throw new InvalidOperationException("Prefab changed since validation.");
                }
                if (!Equals(edit.BeforeManaged, edit.AfterManaged) || !Equals(edit.BeforeEcs, edit.AfterEcs))
                {
                    changed = true;
                    refresh ??= edit.Target.Refresh;
                }
            }
            if (!changed)
            {
                return;
            }

            try
            {
                foreach (FieldEdit edit in group)
                {
                    if (!Equals(edit.BeforeManaged, edit.AfterManaged))
                    {
                        edit.Target.WriteManaged(edit.AfterManaged);
                    }
                }
                refresh?.Invoke();
                // Apply mapped ECS values last, preserving other ECS fields.
                foreach (FieldEdit edit in group)
                {
                    if (edit.Target.WriteEcs != null && !Equals(edit.Target.ReadEcs!(), edit.AfterEcs))
                    {
                        edit.Target.WriteEcs(edit.AfterEcs!);
                    }
                }

                foreach (FieldEdit edit in group)
                {
                    if (!Equals(edit.Target.ReadManaged(), edit.AfterManaged) ||
                        !Equals(edit.Target.ReadEcs?.Invoke(), edit.AfterEcs))
                    {
                        throw new InvalidOperationException($"Verification failed for {edit.Target.Label}.");
                    }
                }
            }
            catch (Exception ex)
            {
                // Best-effort rollback. Generic initializers can have unrelated side effects.
                try
                {
                    foreach (FieldEdit edit in group)
                    {
                        edit.Target.WriteManaged(edit.BeforeManaged);
                    }
                    refresh?.Invoke();
                    foreach (FieldEdit edit in group)
                    {
                        edit.Target.WriteEcs?.Invoke(edit.BeforeEcs!);
                    }
                }
                catch (Exception rollback)
                {
                    throw new InvalidOperationException($"Apply failed: {ex.Message}; rollback failed: {rollback.Message}", ex);
                }
                throw;
            }
        }
    }
}
