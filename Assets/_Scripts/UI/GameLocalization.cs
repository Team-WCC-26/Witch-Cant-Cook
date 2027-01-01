using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Networking;

internal sealed class GameLocalization : MonoBehaviour, ITextPreprocessor
{
    private const string Preference = "Settings.Language";
    private static GameLocalization instance;
    private readonly Dictionary<string, string> sourcesByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> entries = new(StringComparer.Ordinal);
    private readonly List<(Regex Pattern, string Value)> formats = new();
    private readonly HashSet<TMP_Text> labels = new();
    private readonly HashSet<TMP_Text> originalLabels = new();
    private float nextScan;
    private Coroutine sheetRefresh;
    internal static int Language { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Initialize()
    {
        Language = PlayerPrefs.GetInt(Preference, 0) == 1 ? 1 : 0;
        instance = new GameObject(nameof(GameLocalization)).AddComponent<GameLocalization>();
        DontDestroyOnLoad(instance.gameObject);
        instance.Load(Resources.Load<TextAsset>("Localization/GameText")?.text, ',', bundled: true);
    }

    private void OnEnable() => SceneManager.sceneLoaded += OnSceneLoaded;
    private void OnDisable() => SceneManager.sceneLoaded -= OnSceneLoaded;
    private void OnSceneLoaded(Scene scene, LoadSceneMode mode) => Scan();

    private void LateUpdate()
    {
        if (Language == 0 || Time.unscaledTime < nextScan) return;
        Scan();
    }

    internal static void SelectLanguage(int index)
    {
        Language = index == 1 ? 1 : 0;
        PlayerPrefs.SetInt(Preference, Language);
        PlayerPrefs.Save();
        instance?.Refresh();
    }

    internal static void ConfigureSheet(string url, int timeout)
    {
        if (instance == null || string.IsNullOrWhiteSpace(url) || instance.sheetRefresh != null) return;
        instance.sheetRefresh = instance.StartCoroutine(instance.RefreshSheet(ExportUrl(url.Trim()), timeout));
    }

    private static string ExportUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host != "docs.google.com")
            return url;
        var match = Regex.Match(uri.AbsolutePath, @"^/spreadsheets/d/([\w-]+)(?:/edit|/view)?/?$");
        if (!match.Success) return url;
        var gid = Regex.Match(uri.Query + "&" + uri.Fragment, @"[?&#]gid=(\d+)");
        return $"https://docs.google.com/spreadsheets/d/{match.Groups[1].Value}/export?format=tsv&gid={(gid.Success ? gid.Groups[1].Value : "0")}";
    }

    private IEnumerator RefreshSheet(string url, int timeout)
    {
        while (true)
        {
            using (var request = UnityWebRequest.Get(url))
            {
                request.timeout = Mathf.Max(1, timeout);
                yield return request.SendWebRequest();
                if (request.result == UnityWebRequest.Result.Success &&
                    Load(request.downloadHandler.text, '\t')) Refresh();
            }
            yield return new WaitForSecondsRealtime(60);
        }
    }

    internal static void KeepOriginal(TMP_Text label)
    {
        if (instance == null || label == null) return;
        instance.originalLabels.Add(label);
        if (label.textPreprocessor != instance) return;
        instance.labels.Remove(label);
        label.textPreprocessor = null;
        Invalidate(label);
    }

    private void Scan()
    {
        nextScan = Time.unscaledTime + .5f;
        labels.RemoveWhere(label => label == null);
        originalLabels.RemoveWhere(label => label == null);
        foreach (var label in FindObjectsByType<TMP_Text>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (label.textPreprocessor != null || originalLabels.Contains(label)) continue;
            var input = label.GetComponentInParent<TMP_InputField>();
            if (input != null && input.textComponent == label) continue;
            label.textPreprocessor = this;
            labels.Add(label);
            Invalidate(label);
        }
    }

    private void Refresh()
    {
        Scan();
        foreach (var label in labels) Invalidate(label);
    }

    private static void Invalidate(TMP_Text label)
    {
        label.havePropertiesChanged = true;
        label.SetAllDirty();
    }

    string ITextPreprocessor.PreprocessText(string text)
    {
        if (Language == 0 || string.IsNullOrEmpty(text)) return text;
        return Translate(text);
    }

    internal static string DisplayKey(string key)
    {
        if (instance == null || Language == 0 || !instance.sourcesByKey.TryGetValue(key, out string source))
            return string.Empty;
        return instance.entries.TryGetValue(source, out string value) ? value : string.Empty;
    }

    internal static string Display(string text) =>
        instance == null || Language == 0 || string.IsNullOrEmpty(text) ? text : instance.Translate(text);

    private string Translate(string text)
    {
        if (entries.TryGetValue(text, out string translation)) return translation;
        bool hasHangul = false;
        foreach (char c in text)
            if (c >= '가' && c <= '힣') { hasHangul = true; break; }
        if (!hasHangul) return text;
        foreach (var format in formats)
        {
            var match = format.Pattern.Match(text);
            if (!match.Success) continue;
            return Regex.Replace(format.Value, @"\{(\d+)\}", token =>
            {
                var captured = match.Groups["p" + token.Groups[1].Value];
                return !captured.Success ? token.Value :
                    captured.Length < text.Length ? Translate(captured.Value) : captured.Value;
            });
        }
        if (!text.Contains('\n')) return text;
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++) if (lines[i].Length < text.Length) lines[i] = Translate(lines[i]);
        return string.Join("\n", lines);
    }

    private bool Load(string text, char delimiter, bool bundled = false)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var rows = DelimitedText.Read(text, delimiter);
        int header = rows.FindIndex(row => row.Count >= 3 && row[0] == "key" && row[1] == "ko" && row[2] == "en");
        if (header < 0) return false;

        for (int i = header + 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Count < 3 || string.IsNullOrWhiteSpace(row[1]) || string.IsNullOrWhiteSpace(row[2])) continue;
            string key = row[0];
            if (bundled) sourcesByKey[key] = row[1];
            if (sourcesByKey.TryGetValue(key, out string source)) entries[source] = row[2];
            else entries[row[1]] = row[2];
        }

        formats.Clear();
        foreach (var pair in entries.OrderByDescending(pair => pair.Key.Length))
        {
            if (!Regex.IsMatch(pair.Key, @"\{\d+\}")) continue;
            string pattern = Regex.Replace(Regex.Escape(pair.Key), @"\\\{(\d+)}", match =>
                "(?<p" + match.Groups[1].Value + @">[^\r\n]+?)");
            formats.Add((new Regex(@"\A" + pattern + @"\z"), pair.Value));
        }
        return true;
    }
}
