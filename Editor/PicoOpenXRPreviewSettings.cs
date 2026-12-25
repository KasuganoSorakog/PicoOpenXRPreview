using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using UnityEditor;
using UnityEngine;

namespace SoraTools.PicoOpenXRPreview.Editor
{
    internal readonly struct PicoPreviewPathResolution
    {
        internal PicoPreviewPathResolution(string path, string source, bool isManualOverride, string detail = null)
        {
            Path = path;
            Source = source;
            IsManualOverride = isManualOverride;
            Detail = detail;
        }

        internal string Path { get; }
        internal string Source { get; }
        internal bool IsManualOverride { get; }
        internal string Detail { get; }
        internal bool HasPath => !string.IsNullOrWhiteSpace(Path);
    }

    internal static class PicoOpenXRPreviewSettings
    {
        internal const bool DefaultEnabled = false;
        internal const bool DefaultStreamHealthWatchdogEnabled = true;
        internal const bool DefaultMonitorStreamDisconnects = false;
        internal const int DefaultStreamingServicePort = 54000;
        internal const string DefaultStreamingSpeakerName = "Pico Streaming Speaker";
        internal const string PreviewRuntimeName = "PicoPreviewXRRuntime";
        internal const string PreviewManifestFileName = "picopreview-openxr.json";
        internal const string PdcExecutableFileName = "PICO Developer Center.exe";
        internal const string UnityMockRuntimeFeatureId = "com.unity.openxr.feature.mockruntime";
        internal const string UnityMockInteractionFeatureId = "com.unity.openxr.feature.input.mockinteraction";
        internal const string ViveMockRuntimeFeatureId = "vive.openxr.feature.mockruntime";

        private const string SettingsKeyPrefix = "SoraTools.PicoOpenXRPreview.Settings.v2.";
        private const string OpenXRRegistryPath = @"SOFTWARE\Khronos\OpenXR\1";
        private const string UninstallRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string PreviewRuntimeFolderName = "PicoPreviewXRRuntime";
        private const string StreamingRuntimeFolderName = "PicoStreamingXRRuntime";
        private const double StreamingLogResolutionCacheSeconds = 5d;

        private static bool runtimeResolutionCached;
        private static PicoPreviewPathResolution runtimeResolution;
        private static bool pdcResolutionCached;
        private static PicoPreviewPathResolution pdcResolution;
        private static bool streamingLogResolutionCached;
        private static double streamingLogResolutionExpiresAt;
        private static PicoPreviewPathResolution streamingLogResolution;
        private static IReadOnlyList<UninstallEntry> uninstallEntriesCache;

        internal static event Action Changed;

        internal static bool Enabled
        {
            get => EditorPrefs.GetBool(GetKey("Enabled"), DefaultEnabled);
            set => SetBool("Enabled", value, DefaultEnabled);
        }

        internal static string RuntimeManifestOverride
        {
            get => EditorPrefs.GetString(GetKey("RuntimeManifestOverride"), string.Empty);
            set => SetString("RuntimeManifestOverride", value);
        }

        internal static bool StreamHealthWatchdogEnabled
        {
            get => EditorPrefs.GetBool(
                GetKey("StreamHealthWatchdogEnabled"),
                DefaultStreamHealthWatchdogEnabled);
            set => SetBool(
                "StreamHealthWatchdogEnabled",
                value,
                DefaultStreamHealthWatchdogEnabled);
        }

        internal static bool MonitorStreamDisconnects
        {
            get => EditorPrefs.GetBool(
                GetKey("MonitorStreamDisconnects"),
                DefaultMonitorStreamDisconnects);
            set => SetBool(
                "MonitorStreamDisconnects",
                value,
                DefaultMonitorStreamDisconnects);
        }

        internal static string PdcExecutableOverride
        {
            get => EditorPrefs.GetString(GetKey("PdcExecutableOverride"), string.Empty);
            set => SetString("PdcExecutableOverride", value);
        }

        internal static int StreamingServicePort
        {
            get => Mathf.Clamp(
                EditorPrefs.GetInt(GetKey("StreamingServicePort"), DefaultStreamingServicePort),
                1,
                ushort.MaxValue);
            set => SetInt("StreamingServicePort", Mathf.Clamp(value, 1, ushort.MaxValue));
        }

        internal static string StreamingSpeakerName
        {
            get
            {
                string value = EditorPrefs.GetString(
                    GetKey("StreamingSpeakerName"),
                    DefaultStreamingSpeakerName);
                return string.IsNullOrWhiteSpace(value) ? DefaultStreamingSpeakerName : value.Trim();
            }
            set => SetString(
                "StreamingSpeakerName",
                string.IsNullOrWhiteSpace(value) ? DefaultStreamingSpeakerName : value.Trim());
        }

        internal static void InvalidateDiscoveryCache()
        {
            runtimeResolutionCached = false;
            pdcResolutionCached = false;
            streamingLogResolutionCached = false;
            streamingLogResolutionExpiresAt = 0d;
            uninstallEntriesCache = null;
        }

        internal static PicoPreviewPathResolution ResolvePreviewManifest(bool forceRefresh = false)
        {
            if (forceRefresh)
            {
                runtimeResolutionCached = false;
                uninstallEntriesCache = null;
            }

            if (runtimeResolutionCached)
            {
                return runtimeResolution;
            }

            string configuredPath = NormalizePath(RuntimeManifestOverride);
            if (!string.IsNullOrWhiteSpace(configuredPath))
            {
                runtimeResolution = new PicoPreviewPathResolution(
                    configuredPath,
                    "manual per-machine override",
                    true);
                runtimeResolutionCached = true;
                return runtimeResolution;
            }

            var attempted = new List<string>();
            foreach (PathCandidate candidate in EnumeratePreviewManifestCandidates())
            {
                if (string.IsNullOrWhiteSpace(candidate.Path))
                {
                    continue;
                }

                attempted.Add($"{candidate.Source}: {candidate.Path}");
                if (!TryValidatePreviewManifest(
                        candidate.Path,
                        out string normalizedPath,
                        out _,
                        out _,
                        out _))
                {
                    continue;
                }

                runtimeResolution = new PicoPreviewPathResolution(
                    normalizedPath,
                    candidate.Source,
                    false);
                runtimeResolutionCached = true;
                return runtimeResolution;
            }

            runtimeResolution = new PicoPreviewPathResolution(
                null,
                "automatic discovery",
                false,
                attempted.Count == 0
                    ? "No runtime location candidates were available."
                    : $"No valid PICO Preview Runtime was found in {attempted.Count} candidate location(s).");
            runtimeResolutionCached = true;
            return runtimeResolution;
        }

        internal static PicoPreviewPathResolution ResolvePdcExecutable(bool forceRefresh = false)
        {
            if (forceRefresh)
            {
                pdcResolutionCached = false;
                uninstallEntriesCache = null;
            }

            if (pdcResolutionCached)
            {
                return pdcResolution;
            }

            string configuredPath = NormalizePath(PdcExecutableOverride);
            if (!string.IsNullOrWhiteSpace(configuredPath))
            {
                pdcResolution = new PicoPreviewPathResolution(
                    configuredPath,
                    "manual per-machine override",
                    true);
                pdcResolutionCached = true;
                return pdcResolution;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int attemptedCount = 0;
            foreach (PathCandidate candidate in EnumeratePdcExecutableCandidates())
            {
                string normalizedPath = NormalizePath(candidate.Path);
                if (string.IsNullOrWhiteSpace(normalizedPath) || !seen.Add(normalizedPath))
                {
                    continue;
                }

                attemptedCount++;
                if (!IsValidPdcExecutable(normalizedPath, out _))
                {
                    continue;
                }

                pdcResolution = new PicoPreviewPathResolution(normalizedPath, candidate.Source, false);
                pdcResolutionCached = true;
                return pdcResolution;
            }

            pdcResolution = new PicoPreviewPathResolution(
                null,
                "automatic discovery",
                false,
                attemptedCount == 0
                    ? "No PDC executable location candidates were available."
                    : $"PDC was not found in {attemptedCount} candidate location(s).");
            pdcResolutionCached = true;
            return pdcResolution;
        }

        internal static PicoPreviewPathResolution ResolveStreamingServiceLog(bool forceRefresh = false)
        {
            double now = EditorApplication.timeSinceStartup;
            if (forceRefresh)
            {
                streamingLogResolutionCached = false;
                uninstallEntriesCache = null;
            }

            if (streamingLogResolutionCached && now < streamingLogResolutionExpiresAt &&
                (!streamingLogResolution.HasPath || File.Exists(streamingLogResolution.Path)))
            {
                return streamingLogResolution;
            }

            var candidates = new List<PathCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string processPath in GetRunningProcessPaths("ps_server"))
            {
                AddCandidate(
                    candidates,
                    seen,
                    Path.Combine(Path.GetDirectoryName(processPath) ?? string.Empty, "ps_server.log"),
                    "running ps_server location");
            }

            PicoPreviewPathResolution runtime = ResolvePreviewManifest();
            foreach (string path in DeriveStreamingServiceLogCandidates(runtime.Path))
            {
                AddCandidate(candidates, seen, path, "PICO Preview Runtime location");
            }

            foreach (string installRoot in EnumerateStreamingServiceInstallRoots())
            {
                AddCandidate(
                    candidates,
                    seen,
                    Path.Combine(installRoot, "ps_server.log"),
                    "PICO uninstall registry");
            }

            foreach (string programFilesRoot in ProgramFilesRoots())
            {
                AddCandidate(
                    candidates,
                    seen,
                    Path.Combine(programFilesRoot, "Streaming Service", "ps_server.log"),
                    "Windows Program Files");
            }

            AddCandidate(
                candidates,
                seen,
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs",
                    "Streaming Service",
                    "ps_server.log"),
                "LocalAppData Programs");

            PathCandidate bestCandidate = default;
            DateTime bestLastWriteTimeUtc = DateTime.MinValue;
            bool foundCandidate = false;
            foreach (PathCandidate candidate in candidates)
            {
                if (!File.Exists(candidate.Path))
                {
                    continue;
                }

                if (string.Equals(
                        candidate.Source,
                        "running ps_server location",
                        StringComparison.Ordinal))
                {
                    return CacheStreamingLogResolution(
                        new PicoPreviewPathResolution(candidate.Path, candidate.Source, false),
                        now);
                }

                DateTime lastWriteTimeUtc = GetLastWriteTimeUtc(candidate.Path);
                if (!foundCandidate || lastWriteTimeUtc > bestLastWriteTimeUtc)
                {
                    foundCandidate = true;
                    bestCandidate = candidate;
                    bestLastWriteTimeUtc = lastWriteTimeUtc;
                }
            }

            if (foundCandidate)
            {
                return CacheStreamingLogResolution(
                    new PicoPreviewPathResolution(
                        bestCandidate.Path,
                        bestCandidate.Source + " (freshest discovered log)",
                        false),
                    now);
            }

            return CacheStreamingLogResolution(
                new PicoPreviewPathResolution(
                    null,
                    "automatic discovery",
                    false,
                    candidates.Count == 0
                        ? "No Streaming Service log location candidates were available."
                        : $"ps_server.log was not found in {candidates.Count} candidate location(s)."),
                now);
        }

        private static PicoPreviewPathResolution CacheStreamingLogResolution(
            PicoPreviewPathResolution resolution,
            double now)
        {
            streamingLogResolution = resolution;
            streamingLogResolutionCached = true;
            streamingLogResolutionExpiresAt = now + StreamingLogResolutionCacheSeconds;
            return resolution;
        }

        internal static IReadOnlyList<string> DeriveStreamingServiceLogCandidates(
            string runtimeManifestPath)
        {
            var candidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string directory = SafeGetDirectoryName(NormalizePath(runtimeManifestPath));
            for (int depth = 0; depth < 4 && !string.IsNullOrWhiteSpace(directory); depth++)
            {
                AddUniquePath(candidates, seen, Path.Combine(directory, "ps_server.log"));
                directory = SafeGetDirectoryName(directory);
            }

            return candidates;
        }

        private static DateTime GetLastWriteTimeUtc(string path)
        {
            try
            {
                return File.GetLastWriteTimeUtc(path);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        internal static string GetSystemActiveRuntimePath()
        {
            foreach (RegistryView view in RegistryViews())
            {
                try
                {
                    using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using RegistryKey key = baseKey.OpenSubKey(OpenXRRegistryPath);
                    string path = NormalizePath(key?.GetValue("ActiveRuntime") as string);
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        return path;
                    }
                }
                catch
                {
                    // Diagnostics reports the final discovery failure without making registry access fatal.
                }
            }

            return null;
        }

        internal static bool TryValidatePreviewManifest(
            string path,
            out string normalizedPath,
            out string runtimeName,
            out string runtimeLibraryPath,
            out string error)
        {
            normalizedPath = NormalizePath(path);
            runtimeName = null;
            runtimeLibraryPath = null;

            if (string.IsNullOrWhiteSpace(normalizedPath))
            {
                error = "The manifest path is empty.";
                return false;
            }

            if (!File.Exists(normalizedPath))
            {
                error = $"Manifest file not found: {normalizedPath}.";
                return false;
            }

            try
            {
                OpenXRManifest manifest = JsonUtility.FromJson<OpenXRManifest>(File.ReadAllText(normalizedPath));
                runtimeName = manifest?.runtime?.name?.Trim();
                string libraryPath = manifest?.runtime?.library_path;
                if (!string.Equals(runtimeName, PreviewRuntimeName, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Manifest runtime is '{runtimeName ?? "none"}', expected '{PreviewRuntimeName}'.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(libraryPath))
                {
                    error = "Manifest runtime.library_path is empty.";
                    return false;
                }

                runtimeLibraryPath = Path.IsPathRooted(libraryPath)
                    ? Path.GetFullPath(libraryPath)
                    : Path.GetFullPath(Path.Combine(
                        Path.GetDirectoryName(normalizedPath) ?? string.Empty,
                        libraryPath));
                if (!File.Exists(runtimeLibraryPath))
                {
                    error = $"Runtime library not found: {runtimeLibraryPath}.";
                    return false;
                }

                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = $"Invalid OpenXR manifest '{normalizedPath}': {exception.GetBaseException().Message}";
                return false;
            }
        }

        internal static IReadOnlyList<string> DerivePreviewManifestCandidates(string runtimeManifestPath)
        {
            var candidates = new List<string>();
            string normalizedPath = NormalizePath(runtimeManifestPath);
            if (string.IsNullOrWhiteSpace(normalizedPath))
            {
                return candidates;
            }

            string runtimeDirectory = Path.GetDirectoryName(normalizedPath);
            string openXRRuntimeRoot = SafeGetDirectoryName(runtimeDirectory);
            if (!string.IsNullOrWhiteSpace(openXRRuntimeRoot))
            {
                candidates.Add(Path.Combine(
                    openXRRuntimeRoot,
                    PreviewRuntimeFolderName,
                    PreviewManifestFileName));
            }

            string installRoot = SafeGetDirectoryName(openXRRuntimeRoot);
            if (!string.IsNullOrWhiteSpace(installRoot))
            {
                candidates.Add(Path.Combine(
                    installRoot,
                    "openxr_runtime_pc",
                    PreviewRuntimeFolderName,
                    PreviewManifestFileName));
            }

            return candidates;
        }

        internal static string ExtractExecutablePath(string commandOrIcon)
        {
            if (string.IsNullOrWhiteSpace(commandOrIcon))
            {
                return null;
            }

            string value = Environment.ExpandEnvironmentVariables(commandOrIcon.Trim());
            if (value.StartsWith("\"", StringComparison.Ordinal))
            {
                int closingQuote = value.IndexOf('\"', 1);
                if (closingQuote > 1)
                {
                    return NormalizePath(value.Substring(1, closingQuote - 1));
                }
            }

            int executableEnd = value.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (executableEnd >= 0)
            {
                return NormalizePath(value.Substring(0, executableEnd + 4).Trim().Trim('\"'));
            }

            return NormalizePath(value.Trim('\"'));
        }

        internal static bool IsValidPdcExecutable(string path, out string error)
        {
            string normalizedPath = NormalizePath(path);
            if (string.IsNullOrWhiteSpace(normalizedPath))
            {
                error = "The PDC executable path is empty.";
                return false;
            }

            if (!string.Equals(Path.GetExtension(normalizedPath), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                error = $"PDC path is not an executable: {normalizedPath}.";
                return false;
            }

            if (!File.Exists(normalizedPath))
            {
                error = $"PDC executable was not found: {normalizedPath}.";
                return false;
            }

            error = null;
            return true;
        }

        internal static void ResetMachineSettings()
        {
            EditorPrefs.DeleteKey(GetKey("Enabled"));
            EditorPrefs.DeleteKey(GetKey("StreamHealthWatchdogEnabled"));
            EditorPrefs.DeleteKey(GetKey("MonitorStreamDisconnects"));
            EditorPrefs.DeleteKey(GetKey("RuntimeManifestOverride"));
            EditorPrefs.DeleteKey(GetKey("PdcExecutableOverride"));
            EditorPrefs.DeleteKey(GetKey("StreamingServicePort"));
            EditorPrefs.DeleteKey(GetKey("StreamingSpeakerName"));
            InvalidateDiscoveryCache();
            Changed?.Invoke();
        }

        private static IEnumerable<PathCandidate> EnumeratePreviewManifestCandidates()
        {
            var candidates = new List<PathCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string processRuntime = NormalizePath(Environment.GetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                EnvironmentVariableTarget.Process));
            AddCandidate(
                candidates,
                seen,
                processRuntime,
                PicoOpenXRRuntimeOverride.IsOwnedProcessOverride(processRuntime)
                    ? "current PICO Preview Editor override"
                    : "existing process XR_RUNTIME_JSON");
            foreach (string sibling in DerivePreviewManifestCandidates(processRuntime))
            {
                AddCandidate(candidates, seen, sibling, "sibling of the process XR_RUNTIME_JSON runtime");
            }

            foreach (string registryRuntime in EnumerateOpenXRRegistryManifests())
            {
                AddCandidate(candidates, seen, registryRuntime, "OpenXR registry");
                foreach (string sibling in DerivePreviewManifestCandidates(registryRuntime))
                {
                    AddCandidate(candidates, seen, sibling, "sibling of an OpenXR registry runtime");
                }
            }

            foreach (string processPath in GetRunningProcessPaths("ps_server"))
            {
                AddRuntimeCandidatesFromRoot(candidates, seen, Path.GetDirectoryName(processPath), "ps_server location");
            }

            foreach (string installRoot in EnumerateStreamingServiceInstallRoots())
            {
                AddRuntimeCandidatesFromRoot(candidates, seen, installRoot, "PICO uninstall registry");
            }

            foreach (string programFilesRoot in ProgramFilesRoots())
            {
                AddRuntimeCandidatesFromRoot(
                    candidates,
                    seen,
                    Path.Combine(programFilesRoot, "Streaming Service"),
                    "Windows Program Files");
            }

            string localPrograms = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs",
                "Streaming Service");
            AddRuntimeCandidatesFromRoot(candidates, seen, localPrograms, "LocalAppData Programs");
            return candidates;
        }

        private static IEnumerable<PathCandidate> EnumeratePdcExecutableCandidates()
        {
            var candidates = new List<PathCandidate>();
            foreach (string processPath in GetRunningProcessPaths("PICO Developer Center"))
            {
                candidates.Add(new PathCandidate(processPath, "running PDC process"));
            }

            foreach (UninstallEntry entry in EnumeratePicoUninstallEntries())
            {
                if ((entry.DisplayName ?? string.Empty).IndexOf(
                        "PICO Developer Center",
                        StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                candidates.Add(new PathCandidate(
                    ExtractExecutablePath(entry.DisplayIcon),
                    "PDC uninstall registry DisplayIcon"));
                if (!string.IsNullOrWhiteSpace(entry.InstallLocation))
                {
                    candidates.Add(new PathCandidate(
                        Path.Combine(entry.InstallLocation, PdcExecutableFileName),
                        "PDC uninstall registry InstallLocation"));
                }

                string uninstallerPath = ExtractExecutablePath(entry.UninstallString);
                if (!string.IsNullOrWhiteSpace(uninstallerPath))
                {
                    candidates.Add(new PathCandidate(
                        Path.Combine(Path.GetDirectoryName(uninstallerPath) ?? string.Empty, PdcExecutableFileName),
                        "PDC uninstall registry UninstallString"));
                }
            }

            string localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(new PathCandidate(
                Path.Combine(localApplicationData, "Programs", "PICO Developer Center", PdcExecutableFileName),
                "LocalAppData Programs"));
            foreach (string programFilesRoot in ProgramFilesRoots())
            {
                candidates.Add(new PathCandidate(
                    Path.Combine(programFilesRoot, "PICO Developer Center", PdcExecutableFileName),
                    "Windows Program Files"));
            }

            return candidates;
        }

        private static IEnumerable<string> EnumerateOpenXRRegistryManifests()
        {
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (RegistryView view in RegistryViews())
            {
                try
                {
                    using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using RegistryKey openXRKey = baseKey.OpenSubKey(OpenXRRegistryPath);
                    AddUniquePath(paths, seen, openXRKey?.GetValue("ActiveRuntime") as string);

                    using RegistryKey availableRuntimes = baseKey.OpenSubKey(
                        OpenXRRegistryPath + @"\AvailableRuntimes");
                    if (availableRuntimes == null)
                    {
                        continue;
                    }

                    foreach (string valueName in availableRuntimes.GetValueNames())
                    {
                        AddUniquePath(paths, seen, valueName);
                    }
                }
                catch
                {
                    // Other discovery sources remain available when a registry view is inaccessible.
                }
            }

            return paths;
        }

        private static IEnumerable<string> EnumerateStreamingServiceInstallRoots()
        {
            var roots = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (UninstallEntry entry in EnumeratePicoUninstallEntries())
            {
                AddUniquePath(roots, seen, entry.InstallLocation);
                string uninstallerPath = ExtractExecutablePath(entry.UninstallString);
                AddUniquePath(roots, seen, SafeGetDirectoryName(uninstallerPath));
            }

            return roots;
        }

        private static IEnumerable<UninstallEntry> EnumeratePicoUninstallEntries()
        {
            if (uninstallEntriesCache != null)
            {
                return uninstallEntriesCache;
            }

            var entries = new List<UninstallEntry>();
            foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                foreach (RegistryView view in RegistryViews())
                {
                    try
                    {
                        using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
                        using RegistryKey uninstallKey = baseKey.OpenSubKey(UninstallRegistryPath);
                        if (uninstallKey == null)
                        {
                            continue;
                        }

                        foreach (string subKeyName in uninstallKey.GetSubKeyNames())
                        {
                            using RegistryKey entryKey = uninstallKey.OpenSubKey(subKeyName);
                            string displayName = entryKey?.GetValue("DisplayName") as string;
                            string publisher = entryKey?.GetValue("Publisher") as string;
                            if ((displayName ?? string.Empty).IndexOf("PICO", StringComparison.OrdinalIgnoreCase) < 0 &&
                                (publisher ?? string.Empty).IndexOf("PICO", StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                continue;
                            }

                            entries.Add(new UninstallEntry(
                                displayName,
                                publisher,
                                entryKey.GetValue("InstallLocation") as string,
                                entryKey.GetValue("DisplayIcon") as string,
                                entryKey.GetValue("UninstallString") as string));
                        }
                    }
                    catch
                    {
                        // A missing or protected registry view must not break Editor startup.
                    }
                }
            }

            uninstallEntriesCache = entries.AsReadOnly();
            return uninstallEntriesCache;
        }

        private static IEnumerable<string> GetRunningProcessPaths(string processName)
        {
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(processName);
            }
            catch
            {
                return paths;
            }

            foreach (Process process in processes)
            {
                using (process)
                {
                    try
                    {
                        AddUniquePath(paths, seen, process.MainModule?.FileName);
                    }
                    catch
                    {
                        // Protected service processes are covered by registry and standard-path discovery.
                    }
                }
            }

            return paths;
        }

        private static void AddRuntimeCandidatesFromRoot(
            ICollection<PathCandidate> candidates,
            ISet<string> seen,
            string root,
            string source)
        {
            string normalizedRoot = NormalizePath(root);
            if (string.IsNullOrWhiteSpace(normalizedRoot))
            {
                return;
            }

            AddCandidate(
                candidates,
                seen,
                Path.Combine(normalizedRoot, "openxr_runtime_pc", PreviewRuntimeFolderName, PreviewManifestFileName),
                source);
            AddCandidate(
                candidates,
                seen,
                Path.Combine(normalizedRoot, PreviewRuntimeFolderName, PreviewManifestFileName),
                source);

            string parent = Path.GetDirectoryName(normalizedRoot);
            if (!string.IsNullOrWhiteSpace(parent) &&
                string.Equals(Path.GetFileName(normalizedRoot), StreamingRuntimeFolderName, StringComparison.OrdinalIgnoreCase))
            {
                AddCandidate(
                    candidates,
                    seen,
                    Path.Combine(parent, PreviewRuntimeFolderName, PreviewManifestFileName),
                    source + " sibling runtime");
            }
        }

        private static IEnumerable<string> ProgramFilesRoots()
        {
            var roots = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddUniquePath(roots, seen, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            AddUniquePath(roots, seen, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            AddUniquePath(roots, seen, Environment.GetEnvironmentVariable("ProgramW6432"));
            return roots;
        }

        private static IEnumerable<RegistryView> RegistryViews()
        {
            yield return RegistryView.Registry64;
            yield return RegistryView.Registry32;
        }

        private static void AddCandidate(
            ICollection<PathCandidate> candidates,
            ISet<string> seen,
            string path,
            string source)
        {
            string normalizedPath = NormalizePath(path);
            if (!string.IsNullOrWhiteSpace(normalizedPath) && seen.Add(normalizedPath))
            {
                candidates.Add(new PathCandidate(normalizedPath, source));
            }
        }

        private static void AddUniquePath(ICollection<string> values, ISet<string> seen, string path)
        {
            string normalizedPath = NormalizePath(path);
            if (!string.IsNullOrWhiteSpace(normalizedPath) && seen.Add(normalizedPath))
            {
                values.Add(normalizedPath);
            }
        }

        // Mono's Path.GetDirectoryName throws ArgumentException("Invalid path") for empty or
        // malformed input instead of returning null, which used to break the preview window's OnGUI.
        internal static string SafeGetDirectoryName(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                return Path.GetDirectoryName(path);
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (PathTooLongException)
            {
                return null;
            }
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('\"')))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return Environment.ExpandEnvironmentVariables(path.Trim().Trim('\"'));
            }
        }

        private static void SetBool(string name, bool value, bool defaultValue)
        {
            string key = GetKey(name);
            if (EditorPrefs.GetBool(key, defaultValue) == value)
            {
                return;
            }

            EditorPrefs.SetBool(key, value);
            InvalidateDiscoveryCache();
            Changed?.Invoke();
        }

        private static void SetInt(string name, int value)
        {
            string key = GetKey(name);
            if (EditorPrefs.GetInt(key, DefaultStreamingServicePort) == value)
            {
                return;
            }

            EditorPrefs.SetInt(key, value);
            Changed?.Invoke();
        }

        private static void SetString(string name, string value)
        {
            string key = GetKey(name);
            string normalizedValue = value?.Trim() ?? string.Empty;
            if (string.Equals(EditorPrefs.GetString(key, string.Empty), normalizedValue, StringComparison.Ordinal))
            {
                return;
            }

            EditorPrefs.SetString(key, normalizedValue);
            InvalidateDiscoveryCache();
            Changed?.Invoke();
        }

        private static string GetKey(string name)
        {
            const ulong offsetBasis = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offsetBasis;
            string projectPath = Application.dataPath.ToUpperInvariant();
            foreach (char character in projectPath)
            {
                hash ^= character;
                hash *= prime;
            }

            return SettingsKeyPrefix + hash.ToString("X16") + "." + name;
        }

        [Serializable]
        private sealed class OpenXRManifest
        {
            public OpenXRManifestRuntime runtime;
        }

        [Serializable]
        private sealed class OpenXRManifestRuntime
        {
            public string name;
            public string library_path;
        }

        private readonly struct PathCandidate
        {
            internal PathCandidate(string path, string source)
            {
                Path = path;
                Source = source;
            }

            internal string Path { get; }
            internal string Source { get; }
        }

        private readonly struct UninstallEntry
        {
            internal UninstallEntry(
                string displayName,
                string publisher,
                string installLocation,
                string displayIcon,
                string uninstallString)
            {
                DisplayName = displayName;
                Publisher = publisher;
                InstallLocation = installLocation;
                DisplayIcon = displayIcon;
                UninstallString = uninstallString;
            }

            internal string DisplayName { get; }
            internal string Publisher { get; }
            internal string InstallLocation { get; }
            internal string DisplayIcon { get; }
            internal string UninstallString { get; }
        }
    }
}
