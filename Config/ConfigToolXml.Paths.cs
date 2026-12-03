// <copyright file="ConfigToolXml.Paths.cs" company="River-Mochi">
// Copyright (c) 2026 River-Mochi. All rights reserved.
// Licensed under the MIT License. You may not use this file except in compliance with this License.
// See LICENSE file in the project root for full license information.
// This notice and the MIT License notice must be kept with
// all copies or substantial portions of this code.
// ================= </copyright> ======================

// File: Config/ConfigToolXml.Paths.cs
// Purpose: ConfigXml shared fields + path helpers for Config-XML.

namespace ConfigXML
{
    using System.IO;     // Path, Directory, File
    using UnityEngine;   // Application.persistentDataPath

    public static partial class ConfigToolXml
    {
        // File names
        private static readonly string _configFileName = "Config.xml";
        private static readonly string _dumpFileName = "Config_Dump.xml";   // snapshot
        private static readonly string _readmeFileName = "README_Config.txt";

        // One-time migration from old mod folder.
        private const string OldModId = "RealCity";

        // Stub marker line that makes it safe to detect placeholder configs.
        private const string StubMarker = "CFG-STUB";

        private static ConfigurationXml? _config;

        public static ConfigurationXml? Config => _config;

        // --------------------
        // Path helpers
        // --------------------

        private static string GetConfigDirectory()
        {
            var root = Application.persistentDataPath;
            var dir = Path.Combine(root, "ModsData", Mod.ModId);
            Directory.CreateDirectory(dir);
            return dir;
        }

        internal static string GetConfigFilePath()
        {
            var dir = GetConfigDirectory();
            return Path.Combine(dir, _configFileName);
        }

        private static string GetOldConfigFilePath()
        {
            var root = Application.persistentDataPath;
            return Path.Combine(root, "ModsData", OldModId, _configFileName);
        }

        private static string GetReadmeFilePath()
        {
            var dir = GetConfigDirectory();
            return Path.Combine(dir, _readmeFileName);
        }

        private static string GetConfigDumpFilePath()
        {
            var dir = GetConfigDirectory();
            return Path.Combine(dir, _dumpFileName);
        }

    }
}
