using System;
using UnityEngine;

/// <summary>
/// v1.2.0 floating nameplate above the bonded dog.
///
/// Why hand-rolled: vanilla 7DTD has no overhead nameplate for
/// animals (health-bar mods show the localized entity-class name,
/// not an individual name), so SetEntityName alone is not visible
/// in normal play. This is plain Unity: a TextMesh child that
/// billboards to the camera and mirrors EntityK9Shepherd.DogName.
/// Client-side visual only; attached before the server gate in
/// OnUpdateLive so remote copies show it too.
///
/// Chinese names need a CJK-capable dynamic font: try common
/// Windows fonts via Font.CreateDynamicFontFromOSFont, fall back
/// to the TextMesh default if none resolve.
/// </summary>
public class K9Nameplate : MonoBehaviour
{
    public EntityK9Shepherd Dog;

    private TextMesh textMesh;
    private MeshRenderer meshRenderer;
    private string shownName = null;
    private float nextCheckTime;

    private void EnsureBuilt()
    {
        if (textMesh != null) return;
        try
        {
            GameObject go = new GameObject("K9Nameplate");
            go.transform.SetParent(transform, false);
            go.transform.localPosition = new Vector3(0f, 1.55f, 0f);
            go.transform.localScale = Vector3.one;

            textMesh = go.AddComponent<TextMesh>();
            textMesh.anchor = TextAnchor.MiddleCenter;
            textMesh.alignment = TextAlignment.Center;
            textMesh.fontSize = 64;
            textMesh.characterSize = 0.007f;
            textMesh.color = new Color(1f, 0.9f, 0.68f, 1f);
            textMesh.richText = false;

            Font font = PickFont();
            if (font != null)
            {
                textMesh.font = font;
                meshRenderer = go.GetComponent<MeshRenderer>();
                if (meshRenderer != null)
                    meshRenderer.material = font.material;
            }
            if (meshRenderer == null)
                meshRenderer = go.GetComponent<MeshRenderer>();
            Log.Out("[K9] nameplate built, font=" +
                    (textMesh.font != null ? textMesh.font.name : "default"));
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] nameplate build failed: " + ex.Message);
            textMesh = null;
        }
    }

    private static Font PickFont()
    {
        string[] candidates = new string[]
        {
            "Microsoft YaHei", "Microsoft YaHei UI", "SimHei",
            "Noto Sans CJK SC", "Arial"
        };
        for (int i = 0; i < candidates.Length; i++)
        {
            try
            {
                Font f = Font.CreateDynamicFontFromOSFont(candidates[i], 64);
                if (f != null) return f;
            }
            catch (Exception) { }
        }
        return null;
    }

    private void LateUpdate()
    {
        if (Dog == null) return;
        EnsureBuilt();
        if (textMesh == null) return;

        // Refresh text a few times a second (rename shows up at once
        // in practice; no per-frame string work).
        if (Time.time >= nextCheckTime)
        {
            nextCheckTime = Time.time + 0.25f;
            string name = Dog.DogName;
            if (string.IsNullOrEmpty(name)) name = "Sam";
            if (name != shownName)
            {
                shownName = name;
                textMesh.text = name;
            }
            bool show = Dog.HasOwner && !Dog.IsDead();
            if (show)
            {
                Camera cam = Camera.main;
                if (cam != null)
                {
                    float d = Vector3.Distance(
                        cam.transform.position, transform.position);
                    show = d < 35f;
                }
            }
            if (meshRenderer != null && meshRenderer.enabled != show)
                meshRenderer.enabled = show;
        }

        // Billboard: face the camera like player nameplates do.
        Camera main = Camera.main;
        if (main != null && textMesh != null)
            textMesh.transform.rotation = main.transform.rotation;
    }
}
