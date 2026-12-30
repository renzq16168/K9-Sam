using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

/// <summary>
/// v1.1.0 German Shepherd appearance on the vanilla wolf model.
///
/// Why this approach: XML tint/replace-material was removed in A21.1,
/// and a hand-painted texture needs the wolf UV layout, which we do
/// not have offline. But at RUNTIME the mesh itself tells us where
/// everything is: vertex positions (height = back vs belly vs legs),
/// bone weights (which body part each vertex belongs to) and UVs
/// (where that vertex samples the texture). So we generate the coat
/// texture procedurally from the mesh:
///   - back / saddle / ear tips / tail top: black
///   - belly / chest / legs / cheeks: tan (lighter on chest)
///   - muzzle / jaw: near-black
///   - neck: natural dark saddle into tan throat (v1.2.0: the red
///     collar band from v1.1.0 is GONE - Maeda rejected it; the
///     reference shepherd wears a dark collar, and a painted band
///     on fur just looked fake)
/// v1.2.0 naturalising pass: wider/softer colour transitions,
/// desaturated coat colours, stronger original-texture detail
/// weight, and a blur pass on the generated texture so it reads
/// as fur shading instead of flat colour blocks / plastic.
/// multiplied by the original texture's luminance so fur detail,
/// eyes and nose shading survive. The result is applied to cloned
/// materials only on this dog; vanilla wolves are untouched.
///
/// Diagnostics (so the next version can be hand-tuned): renderer,
/// mesh, material, texture and bone names are logged once, Animator
/// parameter names are logged once (to find sit/lie states without
/// guessing), and the original + generated textures are dumped as
/// PNGs under Application.persistentDataPath/K9GermanShepherd/ for
/// Maeda to send back if the coat placement looks wrong.
///
/// Only standard UnityEngine APIs are used. Every step is guarded:
/// any failure leaves the vanilla wolf look and logs why; gameplay
/// code never depends on appearance succeeding.
/// </summary>
public static class K9Appearance
{
    public static string LastReport = "not applied yet";

    private static readonly Dictionary<int, Texture2D> CoatCache =
        new Dictionary<int, Texture2D>();
    private static bool dumpedTextures;
    private static bool loggedAnimators;

    // Desaturated, slightly warm tones (v1.1.0 colours were too
    // saturated/flat and read as plastic under game lighting).
    private static readonly Color BlackCoat = new Color(0.11f, 0.10f, 0.09f, 1f);
    private static readonly Color TanCoat = new Color(0.62f, 0.45f, 0.30f, 1f);
    private static readonly Color CreamCoat = new Color(0.78f, 0.63f, 0.46f, 1f);
    private static readonly Color DarkTanCoat = new Color(0.45f, 0.32f, 0.21f, 1f);

    public static bool TryApply(EntityK9Shepherd dog)
    {
        try
        {
            if (dog == null) return false;
            SkinnedMeshRenderer[] renderers =
                dog.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            if (renderers == null || renderers.Length == 0)
            {
                LastReport = "no SkinnedMeshRenderer found yet (model not loaded?)";
                return false;
            }

            LogAnimatorsOnce(dog);

            int applied = 0;
            List<string> notes = new List<string>();
            for (int i = 0; i < renderers.Length; i++)
            {
                SkinnedMeshRenderer smr = renderers[i];
                if (smr == null || smr.sharedMesh == null) continue;
                string rname = smr.gameObject != null ? smr.gameObject.name : "?";
                string lower = rname.ToLowerInvariant();
                // Eyes/teeth/tongue keep their vanilla material.
                if (lower.IndexOf("eye") >= 0 || lower.IndexOf("teeth") >= 0 ||
                    lower.IndexOf("tongue") >= 0 || lower.IndexOf("mouth") >= 0)
                {
                    notes.Add(rname + ":skipped(part)");
                    continue;
                }
                if (ApplyToRenderer(smr, rname, notes)) applied++;
            }

            LastReport = "renderers=" + renderers.Length + " applied=" + applied +
                         " [" + string.Join("; ", notes.ToArray()) + "]";
            Log.Out("[K9] appearance: " + LastReport);
            return applied > 0;
        }
        catch (Exception ex)
        {
            LastReport = "failed: " + ex.Message;
            Log.Warning("[K9] appearance failed, keeping vanilla wolf look: " + ex.Message);
            return false;
        }
    }

    private static bool ApplyToRenderer(SkinnedMeshRenderer smr, string rname,
        List<string> notes)
    {
        Mesh mesh = smr.sharedMesh;
        Vector3[] verts = mesh.vertices;
        Vector2[] uvs = mesh.uv;
        int[] tris = mesh.triangles;
        if (verts == null || uvs == null || tris == null ||
            verts.Length == 0 || uvs.Length != verts.Length || tris.Length < 3)
        {
            notes.Add(rname + ":no-uv/mesh");
            return false;
        }

        Material[] mats = smr.sharedMaterials;
        if (mats == null || mats.Length == 0)
        {
            notes.Add(rname + ":no-material");
            return false;
        }

        Texture2D coat = null;
        int cacheKey = mesh.GetInstanceID();
        if (!CoatCache.TryGetValue(cacheKey, out coat) || coat == null)
        {
            Texture original = null;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] != null && mats[i].mainTexture != null)
                {
                    original = mats[i].mainTexture;
                    break;
                }
            }
            coat = GenerateCoatTexture(smr, mesh, verts, uvs, tris, original, rname);
            if (coat == null)
            {
                notes.Add(rname + ":coat-gen-failed");
                return false;
            }
            CoatCache[cacheKey] = coat;
        }

        Material[] clones = new Material[mats.Length];
        for (int i = 0; i < mats.Length; i++)
        {
            if (mats[i] == null) { clones[i] = null; continue; }
            Material clone = new Material(mats[i]);
            clone.name = mats[i].name + "_K9Shepherd";
            try { clone.mainTexture = coat; } catch (Exception) { }
            try
            {
                if (clone.HasProperty("_MainTex")) clone.SetTexture("_MainTex", coat);
            }
            catch (Exception) { }
            try
            {
                if (clone.HasProperty("_BaseMap")) clone.SetTexture("_BaseMap", coat);
            }
            catch (Exception) { }
            // Neutralise any grey tint the fur shader multiplies in.
            try { clone.color = Color.white; } catch (Exception) { }
            try
            {
                if (clone.HasProperty("_BaseColor"))
                    clone.SetColor("_BaseColor", Color.white);
            }
            catch (Exception) { }
            clones[i] = clone;
        }
        smr.materials = clones;
        notes.Add(rname + ":ok(verts=" + verts.Length + ")");
        return true;
    }

    private static Color VertexCoatColor(Vector3 v, float minY, float maxY,
        string boneName)
    {
        float h = (maxY > minY) ? (v.y - minY) / (maxY - minY) : 0.5f;
        // Saddle gradient: tan below, black above, soft boundary.
        float saddle = Mathf.SmoothStep(0.38f, 0.78f, h);
        Color c = Color.Lerp(TanCoat, BlackCoat, saddle);
        if (h < 0.50f)
            c = Color.Lerp(CreamCoat, c, Mathf.SmoothStep(0.18f, 0.50f, h));

        if (!string.IsNullOrEmpty(boneName))
        {
            string b = boneName.ToLowerInvariant();
            if (b.IndexOf("neck") >= 0)
            {
                // Natural neck: dark saddle on top fading into a
                // tan throat. No painted collar band.
                Color neck = Color.Lerp(DarkTanCoat, BlackCoat,
                    Mathf.SmoothStep(0.42f, 0.78f, h));
                c = Color.Lerp(c, neck, 0.75f);
            }
            else if (b.IndexOf("leg") >= 0 || b.IndexOf("foot") >= 0 ||
                     b.IndexOf("paw") >= 0 || b.IndexOf("toe") >= 0 ||
                     b.IndexOf("arm") >= 0 || b.IndexOf("thigh") >= 0 ||
                     b.IndexOf("shin") >= 0)
            {
                // Legs are tan on a shepherd, darker towards the top.
                c = Color.Lerp(TanCoat, DarkTanCoat, Mathf.SmoothStep(0.10f, 0.65f, h));
            }
            else if (b.IndexOf("tail") >= 0)
            {
                c = Color.Lerp(DarkTanCoat, BlackCoat, Mathf.SmoothStep(0.30f, 0.75f, h));
            }
            else if (b.IndexOf("jaw") >= 0 || b.IndexOf("muzzle") >= 0 ||
                     b.IndexOf("nose") >= 0 || b.IndexOf("chin") >= 0)
            {
                c = Color.Lerp(DarkTanCoat, BlackCoat, 0.62f);
            }
            else if (b.IndexOf("ear") >= 0)
            {
                c = Color.Lerp(DarkTanCoat, BlackCoat, 0.82f);
            }
            else if (b.IndexOf("head") >= 0 || b.IndexOf("skull") >= 0)
            {
                // Black cap, tan cheeks, wide soft boundary.
                c = Color.Lerp(TanCoat, BlackCoat, Mathf.SmoothStep(0.52f, 0.92f, h));
            }
            else if (b.IndexOf("chest") >= 0 || b.IndexOf("belly") >= 0 ||
                     b.IndexOf("abdomen") >= 0)
            {
                if (h < 0.55f) c = Color.Lerp(CreamCoat, TanCoat, h);
            }
        }
        return c;
    }

    private static Texture2D GenerateCoatTexture(SkinnedMeshRenderer smr,
        Mesh mesh, Vector3[] verts, Vector2[] uvs, int[] tris,
        Texture original, string rname)
    {
        float minY = float.MaxValue, maxY = float.MinValue;
        for (int i = 0; i < verts.Length; i++)
        {
            if (verts[i].y < minY) minY = verts[i].y;
            if (verts[i].y > maxY) maxY = verts[i].y;
        }

        // Dominant bone name per vertex (body-part classification).
        string[] vertBone = new string[verts.Length];
        try
        {
            BoneWeight[] weights = mesh.boneWeights;
            Transform[] bones = smr.bones;
            if (weights != null && bones != null && weights.Length == verts.Length)
            {
                List<string> boneNames = new List<string>();
                for (int i = 0; i < bones.Length; i++)
                    boneNames.Add(bones[i] != null ? bones[i].name : "null");
                Log.Out("[K9] appearance bones (" + rname + "): " +
                        string.Join(", ", boneNames.ToArray()));
                for (int i = 0; i < weights.Length; i++)
                {
                    int idx = weights[i].boneIndex0;
                    float best = weights[i].weight0;
                    if (weights[i].weight1 > best) { best = weights[i].weight1; idx = weights[i].boneIndex1; }
                    if (weights[i].weight2 > best) { best = weights[i].weight2; idx = weights[i].boneIndex2; }
                    if (weights[i].weight3 > best) { idx = weights[i].boneIndex3; }
                    vertBone[i] = (idx >= 0 && idx < bones.Length && bones[idx] != null)
                        ? bones[idx].name : "";
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] appearance bone weights unavailable: " + ex.Message);
        }

        Color[] vertColors = new Color[verts.Length];
        for (int i = 0; i < verts.Length; i++)
            vertColors[i] = VertexCoatColor(verts[i], minY, maxY, vertBone[i]);

        // Original texture pixels (for fur detail / eyes / nose).
        Color[] origPixels = null;
        int origW = 0, origH = 0;
        Texture2D origReadable = null;
        if (original != null)
        {
            origReadable = MakeReadableCopy(original);
            if (origReadable != null)
            {
                origW = origReadable.width;
                origH = origReadable.height;
                try { origPixels = origReadable.GetPixels(); }
                catch (Exception) { origPixels = null; }
            }
            Log.Out("[K9] appearance original texture: name=" + original.name +
                    " size=" + original.width + "x" + original.height +
                    " readableCopy=" + (origPixels != null));
        }

        const int Size = 512;
        Color[] pixels = new Color[Size * Size];
        bool[] filled = new bool[Size * Size];

        for (int t = 0; t + 2 < tris.Length; t += 3)
        {
            int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
            if (i0 < 0 || i1 < 0 || i2 < 0 ||
                i0 >= verts.Length || i1 >= verts.Length || i2 >= verts.Length)
                continue;
            Vector2 uv0 = uvs[i0], uv1 = uvs[i1], uv2 = uvs[i2];
            float x0 = uv0.x * (Size - 1), y0 = uv0.y * (Size - 1);
            float x1 = uv1.x * (Size - 1), y1 = uv1.y * (Size - 1);
            float x2 = uv2.x * (Size - 1), y2 = uv2.y * (Size - 1);
            int minX = Mathf.Clamp(Mathf.FloorToInt(Mathf.Min(x0, Mathf.Min(x1, x2))), 0, Size - 1);
            int maxX = Mathf.Clamp(Mathf.CeilToInt(Mathf.Max(x0, Mathf.Max(x1, x2))), 0, Size - 1);
            int minYp = Mathf.Clamp(Mathf.FloorToInt(Mathf.Min(y0, Mathf.Min(y1, y2))), 0, Size - 1);
            int maxYp = Mathf.Clamp(Mathf.CeilToInt(Mathf.Max(y0, Mathf.Max(y1, y2))), 0, Size - 1);
            float denom = (y1 - y2) * (x0 - x2) + (x2 - x1) * (y0 - y2);
            if (Mathf.Abs(denom) < 0.0001f) continue;
            for (int y = minYp; y <= maxYp; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    float w0 = ((y1 - y2) * (x - x2) + (x2 - x1) * (y - y2)) / denom;
                    float w1 = ((y2 - y0) * (x - x2) + (x0 - x2) * (y - y2)) / denom;
                    float w2 = 1f - w0 - w1;
                    if (w0 < -0.001f || w1 < -0.001f || w2 < -0.001f) continue;
                    Color c = vertColors[i0] * w0 + vertColors[i1] * w1 +
                              vertColors[i2] * w2;
                    float u = uv0.x * w0 + uv1.x * w1 + uv2.x * w2;
                    float v = uv0.y * w0 + uv1.y * w1 + uv2.y * w2;
                    c = ApplyOriginalDetail(c, origPixels, origW, origH, u, v);
                    int p = y * Size + x;
                    pixels[p] = c;
                    filled[p] = true;
                }
            }
        }

        // Dilate into empty texels so UV seams don't show background.
        for (int pass = 0; pass < 4; pass++)
        {
            Color[] next = (Color[])pixels.Clone();
            bool[] nextFilled = (bool[])filled.Clone();
            bool changed = false;
            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                {
                    int p = y * Size + x;
                    if (filled[p]) continue;
                    Color sum = new Color(0f, 0f, 0f, 0f);
                    int n = 0;
                    if (x > 0 && filled[p - 1]) { sum += pixels[p - 1]; n++; }
                    if (x < Size - 1 && filled[p + 1]) { sum += pixels[p + 1]; n++; }
                    if (y > 0 && filled[p - Size]) { sum += pixels[p - Size]; n++; }
                    if (y < Size - 1 && filled[p + Size]) { sum += pixels[p + Size]; n++; }
                    if (n > 0)
                    {
                        next[p] = sum / n;
                        nextFilled[p] = true;
                        changed = true;
                    }
                }
            }
            pixels = next;
            filled = nextFilled;
            if (!changed) break;
        }
        for (int i = 0; i < pixels.Length; i++)
            if (!filled[i]) pixels[i] = DarkTanCoat;

        // Blur pass: soften rasterisation steps / colour-block
        // edges so transitions read as fur shading.
        for (int pass = 0; pass < 2; pass++)
        {
            Color[] blurred = (Color[])pixels.Clone();
            for (int y = 1; y < Size - 1; y++)
            {
                for (int x = 1; x < Size - 1; x++)
                {
                    int p = y * Size + x;
                    blurred[p] = (pixels[p] * 4f + pixels[p - 1] + pixels[p + 1] +
                                  pixels[p - Size] + pixels[p + Size]) / 8f;
                }
            }
            pixels = blurred;
        }

        Texture2D coat = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
        coat.name = "K9ShepherdCoat_" + mesh.name;
        coat.wrapMode = TextureWrapMode.Repeat;
        coat.filterMode = FilterMode.Bilinear;
        for (int i = 0; i < pixels.Length; i++) pixels[i].a = 1f; // force opaque: alpha 0 made the dog invisible
        coat.SetPixels(pixels);
        coat.Apply();

        DumpTexturesOnce(origReadable, coat);
        return coat;
    }

    private static Color ApplyOriginalDetail(Color coat, Color[] origPixels,
        int origW, int origH, float u, float v)
    {
        if (origPixels == null || origW <= 0 || origH <= 0) return coat;
        int x = Mathf.Clamp(Mathf.FloorToInt(u * origW), 0, origW - 1);
        int y = Mathf.Clamp(Mathf.FloorToInt(v * origH), 0, origH - 1);
        Color o = origPixels[y * origW + x];
        float lum = 0.299f * o.r + 0.587f * o.g + 0.114f * o.b;
        // Very dark original texels (eyes, nose, mouth) stay near-black.
        if (lum < 0.07f) return new Color(0.03f, 0.03f, 0.03f, 1f);
        // v1.2.0: original fur detail carries more weight (wider
        // luminance swing + a slice of the original colour) so the
        // coat keeps the wolf texture's fur grain instead of
        // looking airbrushed/plastic.
        float factor = 0.32f + 1.25f * lum;
        Color shaded = new Color(
            Mathf.Clamp01(coat.r * factor),
            Mathf.Clamp01(coat.g * factor),
            Mathf.Clamp01(coat.b * factor), 1f);
        return Color.Lerp(shaded, o, 0.18f);
    }

    private static Texture2D MakeReadableCopy(Texture source)
    {
        try
        {
            int w = Mathf.Clamp(source.width, 16, 2048);
            int h = Mathf.Clamp(source.height, 16, 2048);
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0,
                RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Graphics.Blit(source, rt);
            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = rt;
            Texture2D copy = new Texture2D(w, h, TextureFormat.RGBA32, false);
            copy.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            copy.Apply();
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            copy.name = source.name;
            return copy;
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] appearance texture copy failed: " + ex.Message);
            return null;
        }
    }

    private static void DumpTexturesOnce(Texture2D original, Texture2D coat)
    {
        if (dumpedTextures) return;
        dumpedTextures = true;
        try
        {
            string dir = Path.Combine(Application.persistentDataPath,
                "K9GermanShepherd");
            Directory.CreateDirectory(dir);
            if (original != null)
            {
                string p = Path.Combine(dir, "wolf_original_texture.png");
                File.WriteAllBytes(p, original.EncodeToPNG());
                Log.Out("[K9] appearance dumped original texture: " + p);
            }
            if (coat != null)
            {
                string p = Path.Combine(dir, "k9_generated_coat.png");
                File.WriteAllBytes(p, coat.EncodeToPNG());
                Log.Out("[K9] appearance dumped generated coat: " + p);
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] appearance texture dump failed: " + ex.Message);
        }
    }

    private static void LogAnimatorsOnce(EntityK9Shepherd dog)
    {
        if (loggedAnimators) return;
        loggedAnimators = true;
        try
        {
            Animator[] animators = dog.GetComponentsInChildren<Animator>(true);
            if (animators == null || animators.Length == 0)
            {
                Log.Out("[K9] appearance: no Animator found on dog model.");
                return;
            }
            for (int i = 0; i < animators.Length; i++)
            {
                Animator a = animators[i];
                if (a == null) continue;
                List<string> ps = new List<string>();
                try
                {
                    AnimatorControllerParameter[] pars = a.parameters;
                    for (int j = 0; j < pars.Length; j++)
                        ps.Add(pars[j].name + ":" + pars[j].type);
                }
                catch (Exception) { }
                Log.Out("[K9] animator[" + i + "] object=" +
                        (a.gameObject != null ? a.gameObject.name : "?") +
                        " controller=" +
                        (a.runtimeAnimatorController != null
                            ? a.runtimeAnimatorController.name : "none") +
                        " params=[" + string.Join(", ", ps.ToArray()) + "]");
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] animator log failed: " + ex.Message);
        }
    }
}
