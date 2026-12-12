using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;

// Run in batch mode with -executeMethod StockingContactSmoke.Run (without -quit).
[InitializeOnLoad]
public static class StockingContactSmoke
{
    const string Key = "StockingContactSmoke";
    const float Dt = 1f / 60;
    static int stage, startFrame;
    static double deadline;
    static Camera view;
    static string output, error;
    static int failures;
    static StockingContactSmoke()
    {
        if (SessionState.GetBool(Key, false)) Register();
    }

    public static void Run()
    {
        SessionState.SetBool(Key + ".opts", EditorSettings.enterPlayModeOptionsEnabled);
        EditorSettings.enterPlayModeOptionsEnabled = false;
        EditorSceneManager.OpenScene("Assets/Scenes/Main.unity");
        SessionState.SetBool(Key, true);
        Register();
        EditorApplication.EnterPlaymode();
    }

    static void Register()
    {
        deadline = EditorApplication.timeSinceStartup + 900;
        EditorApplication.update -= Tick;
        EditorApplication.update += Tick;
        Application.logMessageReceived -= Observe;
        Application.logMessageReceived += Observe;
    }

    static void Observe(string message, string trace, LogType type)
    {
        if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert)
            error = message + "\n" + trace;
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static T Field<T>(object item, string name) =>
        (T)item.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(item);

    static void Tick()
    {
        try
        {
            Require(EditorApplication.timeSinceStartup < deadline, "Contact check timed out");
            Require(error == null, error);
            if (!EditorApplication.isPlaying || Time.frameCount < startFrame + 6) return;
            if (stage == 0)
            {
                var id = Environment.GetEnvironmentVariable("KNIT_CASE") ?? "contact";
                output = Path.Combine("Logs", "knit-contact", id);
                Directory.CreateDirectory(output);
                var controller = UnityEngine.Object.FindObjectOfType<CameraController>();
                view = controller.GetComponent<Camera>();
                Check("Keqing", Field<StockingInteraction>(controller, "fabric"), null);
                GameObject.Find("CharacterRoster").transform.Find("YaeMiko").GetComponent<Button>().onClick.Invoke();
                startFrame = Time.frameCount;
                stage++;
                return;
            }
            var actor = UnityEngine.Object.FindObjectOfType<StarRailWardrobeActor>();
            if (!actor || actor.characterId != "YaeMiko" || actor.Stockings == null) return;
            if (actor.Idle) actor.ToggleIdle();
            Check("Yae", actor.Stockings, actor);
            Require(error == null, error);
            Require(failures == 0, failures + " contact failures");
            Debug.Log("KNIT_COMPLETE both characters, failures=" + failures);
            Finish(0);
        }
        catch (Exception ex)
        {
            Debug.LogError("KNIT_FAILED " + ex);
            Finish(1);
        }
    }

    static void Finish(int code)
    {
        SessionState.SetBool(Key, false);
        EditorApplication.update -= Tick;
        Application.logMessageReceived -= Observe;
        EditorSettings.enterPlayModeOptionsEnabled = SessionState.GetBool(Key + ".opts", true);
        EditorApplication.Exit(code);
    }

    static void Check(string name, StockingInteraction cloth, StarRailWardrobeActor actor)
    {
        var oldTarget = view.targetTexture;
        var screen = RenderTexture.GetTemporary(960, 720, 24);
        view.targetTexture = screen;
        float saved = Time.captureDeltaTime;
        Time.captureDeltaTime = Dt;
        try
        {
            var patch = Field<StockingPatch>(cloth, "patch");
            var surface = Field<StockingSurface>(cloth, "surface");
            void Step(Vector2 pointer)
            {
                if (actor) actor.Tick(Dt);
                else cloth.body.BeforeAnimation();
                cloth.Update(pointer, false);
            }
            void Select(int style)
            {
                if (actor) actor.SelectStyle(style);
                else cloth.SelectStyle(style);
            }
            Select(2);
            view.Render();
            Require(surface.body.renderer.isVisible, name + " is not rendered");
            // Fixed 960 x 720 viewer coordinates. Check actual ray hits on both
            // legs so an off-target grab cannot silently pass.
            var grips = actor
                ? new[] { new Vector2(512.76f, 271.80f), new Vector2(434.64f, 196.20f), new Vector2(498.36f, 234.00f), new Vector2(445.44f, 271.80f) }
                : new[] { new Vector2(500.16f, 239.40f), new Vector2(463.44f, 180.00f), new Vector2(496.56f, 207.00f), new Vector2(459.84f, 239.40f) };
            var directions = new[] {new Vector2(1, -.08f), new Vector2(-1,.18f),
                new Vector2(1, .33f), new Vector2(-1,-.31f)};
            var styles = cloth.wardrobe.styles;
            var mesh = Field<Mesh>(patch, "mesh");
            Require(styles.Length >= 17, "Missing wardrobe styles");
            for (int i = 0; i < styles.Length; ++i)
            {
                Select(i);
                float minimum = Range * 1000;
                for (int j = 0; j < grips.Length; ++j)
                {
                    string id = name + "-" + i + "-" + j;
                    var start = grips[j];
                    var hit = cloth.Pick(start);
                    Require(hit.cloth && !hit.hem && hit.bind.w * directions[j].x < 0, id + " invalid grip");
                    float size = Mathf.Lerp(.066f, StockingGrid.MaxRadius, Mathf.InverseLerp(.10f,.69f,hit.bind.y));
                    float reach = size * 1.34f * styles[i].elasticity * (j == 2 ? .84f : .62f);
                    Vector2 delta = directions[j].normalized * reach * view.pixelHeight /
                        (2 * view.WorldToScreenPoint(hit.world).z * Mathf.Tan(view.fieldOfView * Mathf.Deg2Rad * .5f));
                    var target = start + delta;
                    cloth.Begin(hit, start);
                    float gap = Range * 1000;
                    for (int n = 1; n <= 20; n++)
                    {
                        var pixel = Vector2.Lerp(start, target, n / 12f);
                        cloth.Drag(pixel, true);
                        Step(pixel);
                        if (n == 8) gap = MinimumGap(surface, mesh, hit);
                    }
                    Require(patch.Held && cloth.Count == 0 && patch.Tension > .3f, id + " invalid pull " + patch.Tension);
                    if (Environment.GetEnvironmentVariable("KNIT_CASE") != null) Capture(id, hit.world);
                    float held = MinimumGap(surface, mesh, hit);
                    gap = Mathf.Min(gap, held);
                    cloth.Drag(target, false);
                    for (int n = 0; n < 48; ++n)
                    {
                        Step(target);
                        if (n == 4) gap = Mathf.Min(gap, MinimumGap(surface, mesh, hit));
                    }
                    minimum = Mathf.Min(gap, minimum);
                    if (gap < -.01f) failures++;
                    if (gap < -.01f) Debug.Log($"KNIT_GAP {id} held={held:F4} min={gap:F4}mm");
                    Require(!patch.Active && cloth.Count == 0, id + " failed to settle");
                    cloth.Cancel();
                }
                // A deliberate over-limit pull must still open a hole.
                var origin = grips[0];
                var picked = cloth.Pick(origin);
                cloth.Begin(picked, origin);
                var end = origin + Vector2.right * (.42f * view.pixelHeight);
                cloth.Drag(end, true);
                Step(end);
                Require(cloth.Count == 1, "Missing tear " + name + i);
                cloth.Undo();
                Require(cloth.Count == 0, "Undo failed " + name + i);
                Debug.Log($"KNIT_STYLE {name} {i} {styles[i].title} min={minimum:F4}mm");
            }
        }
        finally { Time.captureDeltaTime = saved; view.targetTexture = oldTarget; RenderTexture.ReleaseTemporary(screen); }
    }

    static void Capture(string id, Vector3 target)
    {
        var home = view.transform.position;
        var previous = view.targetTexture;
        var active = RenderTexture.active;
        var rt = RenderTexture.GetTemporary(512, 448, 24, RenderTextureFormat.ARGB32);
        var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
        try
        {
            view.transform.position = target - view.transform.forward *
                (.129f / Mathf.Tan(view.fieldOfView * Mathf.Deg2Rad * .5f));
            view.targetTexture = rt;
            view.Render();
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            tex.Apply();
            File.WriteAllBytes(Path.Combine(output, id + ".png"), tex.EncodeToPNG());
        }
        finally
        {
            view.transform.position = home;
            view.targetTexture = previous;
            RenderTexture.active = active;
            RenderTexture.ReleaseTemporary(rt);
            UnityEngine.Object.Destroy(tex);
        }
    }

    // Independent narrow phase against the animated triangles. Ignore the yarn
    // texture entirely: mesh openings and translucent silk are not penetrations.
    const float Cell = .009f;
    const float Range = .003f;
    struct Face
    {
        public Vector3 origin, normal, u, v;
        public float Gap(Vector3 p)
        {
            var d = p - origin;
            float height = Vector3.Dot(d, normal);
            if (Mathf.Abs(height) >= Range) return Range;
            float x = Vector3.Dot(d, u), y = Vector3.Dot(d, v);
            return x >= -.0001f && y >= -.0001f && x + y <= 1.0001f ? height : Range;
        }
    }

    static Vector3Int CellAt(Vector3 p) => Vector3Int.FloorToInt(p / Cell);
    static float MinimumGap(StockingSurface s, Mesh mesh, StockingSurface.Hit hit)
    {
        var bins = new Dictionary<Vector3Int, List<int>>();
        var faces = new List<Face>();
        var skin = s.body;
        skin.BeginSample();
        foreach (int tile in s.grid.Nearby(hit.bind.y))
        {
            var t = s.grid.GetTile(tile);
            if (t.bounds.SqrDistance(hit.bind) > .17f * .17f) continue;
            int i = t.triangle, a = skin.triangles[i], b = skin.triangles[i+1], c = skin.triangles[i+2];
            if (s.bind[a].w * hit.bind.w <= 0) continue;
            skin.SampleTriangle(i);
            Vector3 p = skin.positions[a], q = skin.positions[b], r = skin.positions[c];
            Vector3 ab = q-p, ac = r-p, cross = Vector3.Cross(ab, ac);
            float det = cross.sqrMagnitude;
            if (det < 1e-19f) continue;
            Vector3 normal = cross / Mathf.Sqrt(det);
            if (Vector3.Dot(normal, skin.normals[a] + skin.normals[b] + skin.normals[c]) < 0) normal = -normal;
            int id = faces.Count;
            faces.Add(new Face { origin = p, normal = normal, u = Vector3.Cross(ac, cross) / det, v = Vector3.Cross(cross, ab) / det });
            var low = CellAt(Vector3.Min(p, Vector3.Min(q, r)) - Range * Vector3.one);
            var high = CellAt(Vector3.Max(p, Vector3.Max(q, r)) + Range * Vector3.one);
            for (int x = low.x; x <= high.x; x++)
                for (int y = low.y; y <= high.y; y++)
                    for (int z = low.z; z <= high.z; z++)
                    {
                        var key = new Vector3Int(x, y, z);
                        if (!bins.TryGetValue(key, out var list)) bins[key] = list = new List<int>();
                        list.Add(id);
                    }
        }
        int tested = 0;
        float minimum = Range;
        void Sample(Vector3 p)
        {
            if (!bins.TryGetValue(CellAt(p), out var candidates)) return;
            float nearest = Range;
            foreach (int id in candidates)
            {
                float d = faces[id].Gap(p);
                if (Mathf.Abs(d) < Mathf.Abs(nearest)) nearest = d;
            }
            if (nearest == Range) return;
            tested++;
            minimum = Mathf.Min(minimum, nearest);
        }
        var vertices = mesh.vertices;
        var tris = mesh.triangles;
        var used = new bool[vertices.Length];
        for (int i = 0; i < tris.Length; i += 3)
        {
            Vector3 a = vertices[tris[i]], b = vertices[tris[i+1]], c = vertices[tris[i+2]];
            Sample((a + b + c) / 3);
            for (int j = 0; j < 3; j++)
            {
                int x = tris[i+j], y = tris[i+(j+1)%3];
                if (!used[x]) { Sample(vertices[x]); used[x] = true; }
                if (x < y) Sample((vertices[x] + vertices[y]) * .5f);
            }
        }
        Require(tested > 10, "Contact probe did not hit the leg");
        return minimum * 1000;
    }
}
