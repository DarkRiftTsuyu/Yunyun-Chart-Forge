// Shows lyrics.json (written by Chart Forge) behind the notes while a custom song plays.
// The layout idea follows FollowTheLyrics' "Edit" mode: each line appears somewhere new as stacked words,
// one of them large. Written from scratch.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.UI;

namespace ChartForge.Lyrics
{
    internal class Word { public double Start, End; public string Text; }
    internal class Line { public double Start, End; public List<Word> Words; }

    [BepInPlugin("ChartForge.Lyrics", "Chart Forge Lyrics", "0.1.0")]
    public class Plugin : BaseUnityPlugin
    {
        ConfigEntry<float> opacity, size, offset;
        Type controllerType;
        UnityEngine.Object controller;
        AudioSource audioSource;
        LyricsLayer layer;
        float nextSearch;

        void Awake()
        {
            opacity = Config.Bind("Lyrics", "Opacity", 0.85f, "0 to 1");
            size = Config.Bind("Lyrics", "Size", 1f, "Text size multiplier");
            offset = Config.Bind("Lyrics", "OffsetSeconds", 0f, "Positive shows lyrics later");
            controllerType = AccessTools.TypeByName("App.InGame.GameController");
            if (controllerType == null) Logger.LogError("GameController not found; the game version may have changed.");
        }

        void Update()
        {
            if (controllerType == null) return;
            if (controller == null)
            {
                if (layer != null) Destroy(layer.gameObject);
                layer = null;
                if (Time.unscaledTime < nextSearch) return;
                nextSearch = Time.unscaledTime + 0.5f;
                var found = FindAnyObjectByType(controllerType);
                if (found == null) return;
                // The song data arrives a little after the controller; keep looking until it does.
                if (TryStart(found)) controller = found;
                return;
            }
            if (layer != null && audioSource != null && audioSource.isPlaying) layer.Show(audioSource.time - offset.Value);
        }

        bool TryStart(UnityEngine.Object game)
        {
            try
            {
                var traverse = Traverse.Create(game);
                var data = traverse.Field("m_Data").GetValue();
                var view = traverse.Field("m_ViewModel").GetValue();
                audioSource = traverse.Field("m_AudioSource").GetValue<AudioSource>();
                if (data == null || view == null || audioSource == null) return false;

                var songId = Traverse.Create(data).Field("MusicName").GetValue<string>();
                var lines = Load(songId);
                if (lines == null) return true; // vanilla song, or no lyrics: nothing to do

                var notes = Traverse.Create(view).Property("NoteRoot").GetValue<RectTransform>();
                var chara = Traverse.Create(view).Property("PlayerChara").GetValue<Component>()
                    ?? Traverse.Create(view).Property("ReactionChara").GetValue<Component>();
                if (notes == null || chara == null) return false;

                var font = Resources.FindObjectsOfTypeAll<Font>().FirstOrDefault(f => f.name.StartsWith("DelaGothicOne"));
                if (font == null)
                {
                    Logger.LogWarning("Dela Gothic One is not loaded; using Arial.");
                    font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                }
                layer = LyricsLayer.Create(notes, chara.transform, font, lines, size.Value, opacity.Value, Logger.LogInfo);
                Logger.LogInfo($"Showing {lines.Count} lyric lines for {songId}.");
                return true;
            }
            catch (Exception e)
            {
                Logger.LogError("Lyrics disabled for this song: " + e);
                return true;
            }
        }

        List<Line> Load(string songId)
        {
            // Folder songs live in Songs; zipped songs are unpacked by YunYunLoader into the temp directory.
            var roots = new[] { Path.Combine(Paths.GameRootPath, "Songs"), Path.Combine(Path.GetTempPath(), "YunYunLoader") };
            foreach (var root in roots.Where(Directory.Exists))
                foreach (var song in Directory.GetFiles(root, "song.json", SearchOption.AllDirectories))
                {
                    try
                    {
                        if ((string)JObject.Parse(File.ReadAllText(song))["ID"] != songId) continue;
                        var file = Path.Combine(Path.GetDirectoryName(song), "lyrics.json");
                        return File.Exists(file) ? JObject.Parse(File.ReadAllText(file))["Lines"].ToObject<List<Line>>() : null;
                    }
                    catch (Exception e) { Logger.LogWarning($"Could not read {song}: {e.Message}"); }
                }
            return null;
        }
    }

    internal class LyricsLayer : MonoBehaviour
    {
        class Shown { public GameObject Root; public CanvasGroup Group; public List<(Word Word, RectTransform Box, Text Text)> Words = new(); public float Faded; }

        static readonly string[] Small = { "the", "a", "an", "and", "or", "but", "of", "to", "in", "on", "at", "is", "it", "i", "you", "me", "my", "we", "be", "so", "that" };

        List<Line> lines;
        Font font;
        float scale, opacity;
        RectTransform area;
        int current = -1;
        Shown now, previous;

        public static LyricsLayer Create(RectTransform notes, Transform chara, Font font, List<Line> lines, float scale, float opacity, Action<object> log)
        {
            // Find where the note layer and the character art branch apart, and sit between them.
            var noteChain = Chain(notes);
            var charaChain = Chain(chara);
            int common = 0;
            while (common < noteChain.Count - 1 && common < charaChain.Count - 1 && noteChain[common + 1] == charaChain[common + 1]) common++;
            var parent = noteChain[common];
            var noteBranch = noteChain[Math.Min(common + 1, noteChain.Count - 1)];
            var charaBranch = charaChain[Math.Min(common + 1, charaChain.Count - 1)];
            log($"Lyrics layer under '{parent.name}': character branch '{charaBranch.name}' #{charaBranch.GetSiblingIndex()}, note branch '{noteBranch.name}' #{noteBranch.GetSiblingIndex()}; " +
                "children: " + string.Join(", ", Enumerable.Range(0, parent.childCount).Select(i => parent.GetChild(i).name)));

            var root = new GameObject("ChartForgeLyrics", typeof(RectTransform), typeof(LayoutElement));
            root.GetComponent<LayoutElement>().ignoreLayout = true;
            var rect = (RectTransform)root.transform;
            rect.SetParent(parent, false);
            rect.SetSiblingIndex(noteBranch.GetSiblingIndex() > charaBranch.GetSiblingIndex() ? noteBranch.GetSiblingIndex() : charaBranch.GetSiblingIndex() + 1);

            // Cover the playfield: the note layer's rectangle, or the character's parent if that has no size.
            var source = notes.rect.width > 100 && notes.rect.height > 100 ? notes : (RectTransform)chara.parent;
            var corners = new Vector3[4];
            source.GetWorldCorners(corners);
            Vector2 min = rect.parent.InverseTransformPoint(corners[0]), max = rect.parent.InverseTransformPoint(corners[2]);
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = max - min;
            rect.localPosition = (min + max) / 2;

            var layer = root.AddComponent<LyricsLayer>();
            layer.lines = lines;
            layer.font = font;
            layer.scale = scale;
            layer.opacity = Mathf.Clamp01(opacity);
            layer.area = rect;
            return layer;
        }

        static List<Transform> Chain(Transform t)
        {
            var chain = new List<Transform>();
            for (; t != null; t = t.parent) chain.Insert(0, t);
            return chain;
        }

        public void Show(double time)
        {
            // A line stays until the next begins, or a moment after it was sung.
            int index = lines.FindLastIndex(l => l.Start - 0.05 <= time);
            if (index >= 0 && time > lines[index].End + 1.5) index = -1;
            if (index != current)
            {
                if (previous != null) Destroy(previous.Root);
                previous = now;
                now = index >= 0 ? Build(lines[index], index) : null;
                current = index;
            }
            if (previous != null)
            {
                previous.Faded += Time.deltaTime;
                previous.Group.alpha = opacity * Mathf.Clamp01(0.45f - previous.Faded * 1.5f);
                if (previous.Faded > 0.3f) { Destroy(previous.Root); previous = null; }
            }
            if (now == null) return;
            foreach (var (word, box, text) in now.Words)
            {
                // Each word slams in on its own syllable: big to normal with a small overshoot.
                float k = Mathf.Clamp01((float)(time - word.Start) / 0.22f);
                text.enabled = time >= word.Start - 0.02;
                float back = 1 + 2.9f * Mathf.Pow(k - 1, 3) + 1.9f * Mathf.Pow(k - 1, 2);
                box.localScale = Vector3.one * Mathf.LerpUnclamped(1.45f, 1f, back);
            }
        }

        Shown Build(Line line, int index)
        {
            var shown = new Shown { Root = new GameObject("Line", typeof(RectTransform), typeof(CanvasGroup)) };
            var root = (RectTransform)shown.Root.transform;
            root.SetParent(area, false);
            shown.Group = shown.Root.GetComponent<CanvasGroup>();
            shown.Group.alpha = opacity;
            shown.Group.blocksRaycasts = false;

            var rows = new List<List<Word>>();
            foreach (var w in line.Words)
                if (rows.Count > 0 && rows[rows.Count - 1].Sum(x => x.Text.Length + 1) + w.Text.Length <= 10) rows[rows.Count - 1].Add(w);
                else rows.Add(new List<Word> { w });

            // The row with the weightiest word is the large one.
            int Score(Word w) => Small.Contains(w.Text.ToLowerInvariant().Trim(',', '.', '!', '?')) ? 0 : w.Text.Length;
            int hero = Enumerable.Range(0, rows.Count).OrderByDescending(r => rows[r].Max(Score)).First();

            float width = area.rect.width, height = area.rect.height;
            float unit = height * 0.1f * scale;
            var random = new System.Random(index * 7919 + 17);
            float total = 0, widest = 0;
            var built = new List<(List<(Word, RectTransform, Text)> Words, float Width, float Height)>();
            for (int r = 0; r < rows.Count; r++)
            {
                int px = Mathf.RoundToInt(unit * (r == hero ? 1f : Mathf.Max(0.5f, 0.66f - 0.1f * (Math.Abs(r - hero) - 1))));
                float rowWidth = 0;
                var words = new List<(Word, RectTransform, Text)>();
                foreach (var word in rows[r])
                {
                    var text = MakeText(root, word.Text.ToUpperInvariant(), px);
                    var box = (RectTransform)text.transform;
                    box.sizeDelta = new Vector2(text.preferredWidth + px * 0.2f, px * 1.3f);
                    rowWidth += box.sizeDelta.x + px * 0.2f;
                    words.Add((word, box, text));
                }
                built.Add((words, rowWidth, px * 1.18f));
                total += px * 1.18f;
                widest = Mathf.Max(widest, rowWidth);
            }

            // Shrink long lines to fit half the playfield.
            float fit = Mathf.Min(1f, Mathf.Min(width * 0.5f / Mathf.Max(1, widest), height * 0.5f / Mathf.Max(1, total)));
            float y = total / 2;
            foreach (var (words, rowWidth, rowHeight) in built)
            {
                float x = -rowWidth / 2;
                foreach (var (word, box, text) in words)
                {
                    box.anchoredPosition = new Vector2(x + box.sizeDelta.x / 2, y - rowHeight / 2);
                    x += box.sizeDelta.x + text.fontSize * 0.2f;
                    shown.Words.Add((word, box, text));
                }
                y -= rowHeight;
            }

            // Alternate sides, and stay clear of the judgement line at the bottom.
            float side = index % 2 == 0 ? -1 : 1;
            float free = Mathf.Max(0, width / 2 - widest * fit / 2 - width * 0.03f);
            root.sizeDelta = Vector2.zero;
            root.localScale = Vector3.one * fit;
            root.anchoredPosition = new Vector2(side * free * (0.45f + 0.55f * (float)random.NextDouble()), height * (-0.02f + 0.24f * (float)random.NextDouble()));
            root.localRotation = Quaternion.Euler(0, 0, random.Next(-5, 6));
            return shown;
        }

        Text MakeText(RectTransform parent, string value, int px)
        {
            var go = new GameObject("Word", typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var text = go.AddComponent<Text>();
            text.font = font;
            text.fontSize = px;
            text.text = value;
            text.alignment = TextAnchor.MiddleCenter;
            text.horizontalOverflow = HorizontalWrapMode.Overflow;
            text.verticalOverflow = VerticalWrapMode.Overflow;
            text.supportRichText = false;
            text.raycastTarget = false;
            text.color = Color.white;

            // Like the PERFECT lettering: magenta-to-blue fill, white edge, deep purple surround.
            // Order matters: each effect wraps everything added before it.
            go.AddComponent<VerticalGradient>();
            var edge = go.AddComponent<Outline>();
            edge.effectColor = Color.white;
            edge.effectDistance = Vector2.one * Mathf.Max(1f, px * 0.035f);
            var surround = go.AddComponent<Outline>();
            surround.effectColor = new Color32(76, 12, 160, 235);
            surround.effectDistance = Vector2.one * Mathf.Max(2f, px * 0.065f);
            return text;
        }
    }

    internal class VerticalGradient : BaseMeshEffect
    {
        static readonly Color32 Top = new Color32(236, 24, 240, 255), Middle = new Color32(140, 58, 255, 255), Bottom = new Color32(58, 196, 255, 255);

        public override void ModifyMesh(VertexHelper helper)
        {
            if (!IsActive()) return;
            var vertex = new UIVertex();
            var rect = ((RectTransform)transform).rect;
            var half = GetComponent<Text>().fontSize * 0.45f;
            for (int i = 0; i < helper.currentVertCount; i++)
            {
                helper.PopulateUIVertex(ref vertex, i);
                float k = Mathf.InverseLerp(rect.center.y - half, rect.center.y + half, vertex.position.y);
                vertex.color = k > 0.5f ? Color32.Lerp(Middle, Top, (k - 0.5f) * 2) : Color32.Lerp(Bottom, Middle, k * 2);
                helper.SetUIVertex(vertex, i);
            }
        }
    }
}
