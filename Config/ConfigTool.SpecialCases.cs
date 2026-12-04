// <copyright file="ConfigTool.SpecialCases.cs" company="River-Mochi">
// Copyright (c) 2026 River-Mochi. All rights reserved.
// Licensed under the MIT License. You may not use this file except in compliance with this License.
// See LICENSE file in the project root for full license information.
// This notice and the MIT License notice must be kept with
// all copies or substantial portions of this code.
// ================= </copyright> ======================

// Targeted ECS field updates for known prefab components.
namespace ConfigXML
{
    using Game.Prefabs;
    using System;
    using System.Reflection;
    using Unity.Entities;

    public static partial class ConfigTool
    {
        private static bool TryBindEcs(TargetField target)
        {
            if (target.Component is Workplace)
            {
                string name = target.Name == "m_Workplaces" ? "m_MaxWorkers" : target.Name;
                return BindEcsField<WorkplaceData>(target, name);
            }

            if (target.Component is DeathcareFacility)
            {
                // Capacity changes can alter archetypes. Keep the legacy initialization
                // path for other custom fields; the shipped rate is a direct update.
                if (target.Name == "m_ProcessingRate")
                {
                    return BindEcsField<DeathcareFacilityData>(target, target.Name);
                }
            }
            return false;
        }

        private static bool BindEcsField<T>(TargetField target, string fieldName)
            where T : unmanaged, IComponentData
        {
            FieldInfo? field = typeof(T).GetField(fieldName, BindingFlags.Instance | BindingFlags.Public);
            if (field == null || field.FieldType != target.Requested.GetType())
            {
                return false;
            }
            if (!s_EntityManager.HasComponent<T>(target.Entity))
            {
                throw new InvalidOperationException($"Missing ECS component {typeof(T).Name}.");
            }
            target.ReadEcs = () => field.GetValue(s_EntityManager.GetComponentData<T>(target.Entity))!;
            target.WriteEcs = value =>
            {
                object boxed = s_EntityManager.GetComponentData<T>(target.Entity);
                field.SetValue(boxed, value);
                s_EntityManager.SetComponentData(target.Entity, (T)boxed);
            };
            return true;
        }
    }
}
