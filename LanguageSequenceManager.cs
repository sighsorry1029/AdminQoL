using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using Valheim.SettingsGui;
using YamlDotNet.Serialization;

namespace AdminQoL;

internal static class LanguageSequenceManager
{
    internal const string FileName = "LanguageSequence.yml";

    private const string EnglishLanguage = "English";
    private const string FileHeader =
        "# AdminQoL language cycle order.\n" +
        "# Right follows top to bottom, left follows bottom to top, and the sequence wraps.\n" +
        "# Use Valheim's internal language IDs. Missing runtime languages are appended automatically.\n";

    private static readonly IDeserializer Deserializer = new DeserializerBuilder().Build();
    private static readonly ISerializer Serializer = new SerializerBuilder().Build();
    private static string _filePath = "";
    private static List<string> _sequence = new();
    private static bool _isReady;

    internal static void Initialize(string configDirectory)
    {
        _filePath = Path.Combine(configDirectory, FileName);
        _sequence = new List<string>();
        _isReady = false;
    }

    internal static void Refresh()
    {
        List<string> runtimeLanguages;
        try
        {
            runtimeLanguages = NormalizeRuntimeLanguages(Localization.instance.GetLanguages());
        }
        catch (Exception ex)
        {
            AdminQoLPlugin.Log.LogWarning($"Failed to inspect Valheim's language sequence: {ex.Message}");
            return;
        }

        if (runtimeLanguages.Count == 0)
        {
            AdminQoLPlugin.Log.LogWarning("Valheim reported no languages; keeping the current language cycling behavior.");
            return;
        }

        if (!runtimeLanguages.Any(language =>
                string.Equals(language, EnglishLanguage, StringComparison.OrdinalIgnoreCase)))
        {
            AdminQoLPlugin.Log.LogWarning("Valheim's language list does not contain English; using its original language cycling behavior.");
            _sequence = new List<string>();
            _isReady = false;
            return;
        }

        runtimeLanguages = RotateToEnglish(runtimeLanguages);
        if (string.IsNullOrWhiteSpace(_filePath))
        {
            ApplyFallback(runtimeLanguages);
            return;
        }

        if (!File.Exists(_filePath))
        {
            if (TryGenerateFile(runtimeLanguages))
            {
                ApplySequence(runtimeLanguages);
                return;
            }

            if (!File.Exists(_filePath))
            {
                ApplyFallback(runtimeLanguages);
                return;
            }
        }

        try
        {
            string yaml = File.ReadAllText(_filePath);
            List<string>? configuredLanguages = Deserializer.Deserialize<List<string>>(yaml);
            if (configuredLanguages == null || configuredLanguages.Count == 0)
            {
                throw new InvalidDataException("the file must contain at least one language ID");
            }

            List<string> resolvedSequence = ResolveSequence(configuredLanguages, runtimeLanguages);
            if (resolvedSequence.Count == 0)
            {
                throw new InvalidDataException("the file does not contain a supported language ID");
            }

            ApplySequence(resolvedSequence);
        }
        catch (Exception ex)
        {
            AdminQoLPlugin.Log.LogWarning($"Failed to load {FileName}; keeping the last valid or default sequence: {ex.Message}");
            ApplyFallback(runtimeLanguages);
        }
    }

    internal static bool TryGetAdjacentLanguage(string language, int direction, out string result)
    {
        result = "";
        if (!_isReady || _sequence.Count == 0 || (direction != -1 && direction != 1))
        {
            return false;
        }

        int currentIndex = _sequence.FindIndex(candidate =>
            string.Equals(candidate, language, StringComparison.OrdinalIgnoreCase));
        if (currentIndex < 0)
        {
            return false;
        }

        int nextIndex = currentIndex + direction;
        if (nextIndex < 0)
        {
            nextIndex = _sequence.Count - 1;
        }
        else if (nextIndex >= _sequence.Count)
        {
            nextIndex = 0;
        }

        result = _sequence[nextIndex];
        return true;
    }

    internal static void Shutdown()
    {
        _filePath = "";
        _sequence = new List<string>();
        _isReady = false;
    }

    private static List<string> NormalizeRuntimeLanguages(IEnumerable<string> languages)
    {
        List<string> normalized = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string language in languages)
        {
            string candidate = language?.Trim() ?? "";
            if (candidate.Length > 0 && seen.Add(candidate))
            {
                normalized.Add(candidate);
            }
        }

        return normalized;
    }

    private static List<string> ResolveSequence(
        IEnumerable<string> configuredLanguages,
        IReadOnlyList<string> runtimeLanguages)
    {
        Dictionary<string, string> canonicalLanguages = runtimeLanguages.ToDictionary(
            language => language,
            language => language,
            StringComparer.OrdinalIgnoreCase);
        List<string> resolved = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<string> unknown = new();
        List<string> duplicates = new();

        foreach (string configuredLanguage in configuredLanguages)
        {
            string candidate = configuredLanguage?.Trim() ?? "";
            if (candidate.Length == 0 || !canonicalLanguages.TryGetValue(candidate, out string canonicalLanguage))
            {
                unknown.Add(candidate.Length == 0 ? "<empty>" : candidate);
                continue;
            }

            if (!seen.Add(canonicalLanguage))
            {
                duplicates.Add(candidate);
                continue;
            }

            resolved.Add(canonicalLanguage);
        }

        if (unknown.Count > 0)
        {
            AdminQoLPlugin.Log.LogWarning($"Ignored unsupported language IDs in {FileName}: {string.Join(", ", unknown.Distinct(StringComparer.OrdinalIgnoreCase))}");
        }

        if (duplicates.Count > 0)
        {
            AdminQoLPlugin.Log.LogWarning($"Ignored duplicate language IDs in {FileName}: {string.Join(", ", duplicates.Distinct(StringComparer.OrdinalIgnoreCase))}");
        }

        if (resolved.Count == 0)
        {
            return resolved;
        }

        string? english = runtimeLanguages.FirstOrDefault(language =>
            string.Equals(language, EnglishLanguage, StringComparison.OrdinalIgnoreCase));
        if (english != null && seen.Add(english))
        {
            resolved.Insert(0, english);
            AdminQoLPlugin.Log.LogWarning($"Added the missing '{english}' anchor to {FileName}.");
        }

        resolved = RotateToEnglish(resolved);
        List<string> missing = runtimeLanguages.Where(seen.Add).ToList();
        if (missing.Count > 0)
        {
            resolved.AddRange(missing);
            AdminQoLPlugin.Log.LogWarning($"Appended runtime languages missing from {FileName}: {string.Join(", ", missing)}");
        }

        return resolved;
    }

    private static List<string> RotateToEnglish(IReadOnlyList<string> languages)
    {
        int englishIndex = -1;
        for (int index = 0; index < languages.Count; index++)
        {
            if (string.Equals(languages[index], EnglishLanguage, StringComparison.OrdinalIgnoreCase))
            {
                englishIndex = index;
                break;
            }
        }

        if (englishIndex <= 0)
        {
            return languages.ToList();
        }

        return languages.Skip(englishIndex).Concat(languages.Take(englishIndex)).ToList();
    }

    private static bool TryGenerateFile(IReadOnlyList<string> runtimeLanguages)
    {
        try
        {
            string contents = FileHeader + Serializer.Serialize(runtimeLanguages);
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            using FileStream stream = new(_filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using StreamWriter writer = new(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.Write(contents);
            AdminQoLPlugin.Log.LogInfo($"Created {FileName}.");
            return true;
        }
        catch (IOException) when (File.Exists(_filePath))
        {
            return false;
        }
        catch (Exception ex)
        {
            AdminQoLPlugin.Log.LogWarning($"Failed to create {FileName}: {ex.Message}");
            return false;
        }
    }

    private static void ApplyFallback(IReadOnlyList<string> runtimeLanguages)
    {
        if (!_isReady)
        {
            ApplySequence(runtimeLanguages);
            return;
        }

        Dictionary<string, string> canonicalLanguages = runtimeLanguages.ToDictionary(
            language => language,
            language => language,
            StringComparer.OrdinalIgnoreCase);
        List<string> fallback = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string language in _sequence)
        {
            if (canonicalLanguages.TryGetValue(language, out string canonicalLanguage) && seen.Add(canonicalLanguage))
            {
                fallback.Add(canonicalLanguage);
            }
        }

        fallback.AddRange(runtimeLanguages.Where(seen.Add));
        ApplySequence(RotateToEnglish(fallback));
    }

    private static void ApplySequence(IReadOnlyList<string> sequence)
    {
        bool changed = !_isReady || !_sequence.SequenceEqual(sequence, StringComparer.Ordinal);
        _sequence = sequence.ToList();
        _isReady = true;
        if (changed)
        {
            AdminQoLPlugin.Log.LogInfo($"Using language sequence with {_sequence.Count} entries.");
        }
    }
}

[HarmonyPatch(typeof(GameplaySettings), nameof(GameplaySettings.Initialize))]
internal static class GameplaySettingsLanguageSequencePatch
{
    private static void Postfix()
    {
        LanguageSequenceManager.Refresh();
    }
}

[HarmonyPatch(typeof(Localization), nameof(Localization.GetNextLanguage), new[] { typeof(string) })]
internal static class NextLanguageSequencePatch
{
    private static bool Prefix(string lang, ref string __result)
    {
        if (!LanguageSequenceManager.TryGetAdjacentLanguage(lang, 1, out string nextLanguage))
        {
            return true;
        }

        __result = nextLanguage;
        return false;
    }
}

[HarmonyPatch(typeof(Localization), nameof(Localization.GetPrevLanguage), new[] { typeof(string) })]
internal static class PreviousLanguageSequencePatch
{
    private static bool Prefix(string lang, ref string __result)
    {
        if (!LanguageSequenceManager.TryGetAdjacentLanguage(lang, -1, out string previousLanguage))
        {
            return true;
        }

        __result = previousLanguage;
        return false;
    }
}
