using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

public sealed class StockingPatch : IDisposable
{
    const float SkinGap = .00048f;
    const float Step = 1f / 120f;
    struct Node
    {
        public int triangle;
        public float along, spring, drag, crease;
        public Vector3 bind, bary, rest, normal, offset, velocity, force, renderNormal, restNormal, position, neighbourOffset;
        public float influence, grip, area, restArea, extension, failure, load, neighbourWeight, travel, contact;
        public bool hole;
    }

    struct Edge
    {
        public int a, b, next;
        public Vector3 rest;
        public float length, inverseLength;
    }

    readonly StockingSurface surface;
    readonly StockingDamage damage;
    readonly Mesh mesh = new Mesh
    {
        name = "Lifted knit",
        indexFormat = IndexFormat.UInt32
    };
    readonly GameObject patch;
    readonly MeshRenderer renderer;
    readonly Material material;
    readonly MaterialPropertyBlock state = new MaterialPropertyBlock();
    readonly List<int> selectedTiles = new List<int>();
    readonly int[] weld;
    readonly List<int> usedWelds = new List<int>();
    // Triangle offsets are multiples of three. Zero marks an inactive triangle.
    readonly int[] tileStarts;
    // The UV islands and painted colours never change. Cache one record per
    // welded knot and UV island, retaining separate draw vertices at seams.
    struct Island
    {
        public Vector2 uv;
        public Color color;
        public int next, generation, vertex;
    }
    readonly int[] firstIsland, islandForSample;
    readonly List<Island> islands;
    int generation, preparedTiles;
    readonly List<int> tileVertices = new List<int>();
    readonly List<int> nodeForVertex = new List<int>(), triangles = new List<int>();
    struct MovingVertex
    {
        public Vector3 position, normal;
        public Color color;
    }
    struct FixedVertex
    {
        public Vector2 uv;
        public Vector4 bind;
    }
    static readonly VertexAttributeDescriptor[] Layout =
    {
        new VertexAttributeDescriptor(VertexAttribute.Position),
        new VertexAttributeDescriptor(VertexAttribute.Normal),
        new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.Float32, 4),
        new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 1),
        new VertexAttributeDescriptor(VertexAttribute.TexCoord2, VertexAttributeFormat.Float32, 4, 1)
    };
    readonly List<MovingVertex> moving = new List<MovingVertex>();
    readonly List<FixedVertex> fixedVertices = new List<FixedVertex>();
    readonly Transform[, ] legs = new Transform[2, 3];
    readonly float[,] jointHeight = new float[2, 3];
    // Keep topology scratch out of the hot solver nodes. Reuse it between grabs.
    int[] firstEdge = new int[1024];
    Node[] nodes = new Node[1024];
    Edge[] edges = new Edge[4096];
    int count, edgeCount;
    float radius, clock, elapsed, limit, lift, strain, release;
    float lastPullDistance, loadingRate;
    Vector3 pull, actualPin;
    // One small source-chart field decides whether a course belongs to the
    // fitted surface or the displaced cloth. Both draw calls sample it.
    const int TransferSize = 256;
    struct TransferSample
    {
        public int pixel, a, b, c;
        public float u, v;
    }
    Texture2D transferTexture;
    byte[] transferPixels;
    int[] transferMarks;
    TransferSample[] transferSamples;
    Vector2[] transferPoints = Array.Empty<Vector2>();
    Vector3[] transferDeltas = Array.Empty<Vector3>();
    int transferGeneration, transferCount;
    float transferMaxDistance;
    static readonly int TransferProperty = Shader.PropertyToID("_KnitTransfer");
    static readonly int TransferRectProperty = Shader.PropertyToID("_KnitTransferRect");
    static readonly int TransferActiveProperty = Shader.PropertyToID("_KnitTransferActive");
    StockingSurface.Hit hit;
    internal bool ContainsTriangle(int triangle) => tileStarts[triangle / 3] != 0;

    // Interpolate the same subdivided triangle that the visible cloth uses.
    // This keeps the roots of loose fibres attached during asymmetric recoil.
    internal Vector3 OffsetAt(int triangle, Vector3 bary)
    {
        int start = tileStarts[triangle / 3] - 1;
        if (start < 0)
            return Vector3.zero;
        return SamplePatch(start,bary,false);
    }

    Vector3 SamplePatch(int start, Vector3 bary, bool absolute)
    {
        int divisions = Mathf.RoundToInt(Mathf.Sqrt(surface.grid.indices.Length / 3f));
        float x = Mathf.Clamp01(bary.y) * divisions;
        float y = Mathf.Clamp01(bary.z) * divisions;
        int row = Mathf.Min((int)y, divisions - 1);
        int col = Mathf.Min((int)x, divisions - row - 1);
        int a = start + row * (divisions + 1) - row * (row - 1) / 2 + col;
        int b = a + 1, c = a + divisions + 1 - row;
        float u = x - col, v = y - row;
        if (u + v > 1 && col + row < divisions - 1)
            return SampleVertex(c + 1,absolute) * (u + v - 1) + SampleVertex(b,absolute) * (1 - v) + SampleVertex(c,absolute) * (1 - u);
        return SampleVertex(a,absolute) * (1 - u - v) + SampleVertex(b,absolute) * u + SampleVertex(c,absolute) * v;
    }

    Vector3 SampleVertex(int vertex, bool absolute)
    {
        ref Node n = ref nodes[nodeForVertex[tileVertices[vertex]]];
        return absolute ? n.position : n.position - n.rest;
    }

    internal Vector4 BindPoint => hit.bind;
    internal Vector3 SkinContact => hit.part.Contact(hit.triangle, hit.bary);
    internal float RelativeTension(float distance) => distance / limit;
    internal float Side => hit.bind.w;
    public bool Active => patch.activeSelf;
    public bool Held { get; private set; }

    bool rupturing;
    public bool Pinched => Held || (rupturing && elapsed < .085f);
    public float RuptureAge => rupturing ? elapsed : 1f;
    public float Tension { get; private set; }
    public Vector3 Anchor => surface.Space.TransformPoint(surface.Point(hit.triangle, hit.bary, surface.body.positions));
    public Vector3 Normal => surface.Space.TransformDirection(surface.Point(hit.triangle, hit.bary, surface.body.normals).normalized);
    // The pressure model averages nearby knots. The cursor follows the
    // exact material point on the rendered, subdivided triangle instead.
    public Vector3 Pin => surface.Space.TransformPoint(SamplePatch(tileStarts[hit.triangle / 3] - 1,hit.bary,true));

    public StockingPatch(StockingSurface surface, StockingDamage damage)
    {
        this.surface = surface;
        tileStarts = new int[surface.body.triangles.Length / 3];
        weld = new int[surface.grid.WeldCount];
        firstIsland = new int[weld.Length];
        islandForSample = new int[surface.grid.weld.Length];
        islands = new List<Island>(weld.Length + weld.Length / 8);
        this.damage = damage;
        var bones = surface.body.renderer.bones;
        for (int i = 0; i < bones.Length; i++)
        {
            var t = bones[i];
            if (!t) continue;
            int segment = t.name == "ThighL" || t.name == "ThighR" ? 0 :
                t.name == "KneeL" || t.name == "KneeR" ? 1 :
                t.name == "FootL" || t.name == "FootR" ? 2 : -1;
            int side = t.name.EndsWith("L") ? 1 : 0;
            if (t.name.StartsWith("Bip001 "))
            {
                // The FBX's anatomical right side has positive bind-space X.
                segment = t.name.EndsWith(" Thigh") ? 0 : t.name.EndsWith(" Calf") ? 1 : t.name.EndsWith(" Foot") ? 2 : -1;
                side = t.name.Contains(" R ") ? 1 : 0;
            }
            if (segment < 0) continue;
            legs[side, segment] = t;
            jointHeight[side, segment] = surface.poses[i].inverse.MultiplyPoint3x4(Vector3.zero).y;
        }

        patch = new GameObject("Stocking fold")
        {
            layer = surface.Space.gameObject.layer
        };
        patch.transform.SetParent(surface.Space, false);
        mesh.MarkDynamic();
        patch.AddComponent<MeshFilter>().sharedMesh = mesh;
        material = new Material(surface.body.renderer.sharedMaterials[surface.materialIndex]);
        material.SetShaderPassEnabled("ToonOutlineLit", false);
        material.SetFloat("_CullMode", 0);
        material.SetFloat("_FabricBlend", (float)BlendMode.OneMinusSrcAlpha);
        material.SetFloat("_FabricSource", (float)BlendMode.SrcAlpha);
        material.renderQueue = (int)RenderQueue.Transparent;
        material.SetShaderPassEnabled("DepthOnly", false);
        material.SetShaderPassEnabled("DepthNormals", false);
        renderer = patch.AddComponent<MeshRenderer>();
        renderer.sharedMaterial = material;
        patch.SetActive(false);
        state.SetTexture("_FiberTile", Resources.Load<Texture2D>("Stockings/Fiber"));
        Sync();
#if UNITY_WEBGL && !UNITY_EDITOR
        // Link the transparent patch variant before the first touch. The
        // degenerate triangle uses the real two-stream layout but covers no pixels.
        mesh.SetVertexBufferParams(3, Layout);
        mesh.SetVertexBufferData(new MovingVertex[3], 0, 0, 3, 0);
        mesh.SetVertexBufferData(new FixedVertex[3], 0, 0, 3, 1);
        mesh.SetTriangles(new[] { 0, 1, 2 }, 0, false);
        mesh.bounds = surface.body.renderer.localBounds;
        Graphics.DrawMesh(mesh, surface.Space.localToWorldMatrix, material, patch.layer,
            null, 0, state, ShadowCastingMode.Off, false);
#endif
    }

    float gloss;
    Vector2 hemOffsets;
    Vector4 hemGrip;
    static readonly int HemProperty = Shader.PropertyToID("_HoseHemOffset");
    static readonly int HemGripProperty = Shader.PropertyToID("_HoseHemGrip");

    internal float KneeHeight(float side) => jointHeight[side > 0 ? 1 : 0, 1];

    // A chart height remains attached to the same leg as its bones move.
    internal Vector3 LegCenter(float side, float height)
    {
        int leg = side > 0 ? 1 : 0;
        int a = height > jointHeight[leg, 1] ? 0 : 1;
        float t = (height - jointHeight[leg, a]) / (jointHeight[leg, a + 1] - jointHeight[leg, a]);
        return Vector3.LerpUnclamped(legs[leg, a].position, legs[leg, a + 1].position, t);
    }

    // Compare the two leg axes at the picked height in camera space. This
    // survives panning, zooming, turning around and the idle weight shift.
    public float ScreenSeparation(Camera camera, StockingSurface.Hit contact)
    {
        int side=contact.bind.w>0 ? 1 : 0;
        int segment=contact.bind.y>.49f ? 0 : 1;
        Vector3 a=legs[side,segment].position, b=legs[side,segment+1].position;
        float t=Mathf.Clamp01(Vector3.Dot(contact.world-a,b-a)/(b-a).sqrMagnitude);
        Vector3 other=Vector3.Lerp(legs[1-side,segment].position,legs[1-side,segment+1].position,t);
        return camera.WorldToScreenPoint(Vector3.Lerp(a,b,t)).x-camera.WorldToScreenPoint(other).x;
    }

    public void Sync(float value, Vector2 offsets = default)
    {
        gloss = value;
        hemOffsets = offsets;
        Sync();
    }

    internal void SetHemState(Vector2 offsets, Vector4 grip)
    {
        if (offsets.Equals(hemOffsets) && grip.Equals(hemGrip)) return;
        hemOffsets = offsets;
        hemGrip = grip;
        damage.SetHemPose(offsets, grip);
        surface.body.SetHemCoverage(damage.Style.Top, offsets, grip, damage.Style.HasHem);
        surface.body.AdvanceRelief(surface.bind, hit.bind, radius, release, RuptureAge);
        state.SetVector(HemProperty, new Vector4(offsets.x, offsets.y, 0, 0));
        state.SetVector(HemGripProperty, grip);
        ApplyBody();
        if (Active) ApplyPatch();
    }

    public void Sync()
    {
        if (!surface.body.renderer || !patch)
            return;
        damage.SetHemPose(hemOffsets, hemGrip);
        surface.body.SetHemCoverage(damage.Style?.Top ?? 1f, hemOffsets, hemGrip, damage.Style?.HasHem ?? false);
        surface.body.UpdateRelief(surface.bind, damage, rupturing);
        surface.body.AdvanceRelief(surface.bind, hit.bind, radius, release, RuptureAge);
        state.SetFloat("_KnitRecovering",surface.body.HasPressure ? 1 : 0);
        state.SetTexture("_KnitRecovery",surface.body.RecoveryTexture);
        state.SetFloat("_KnitRelease", release);
        var style = damage.Style;
        if (style != null)
        {
            state.SetVector("_HoseDye", style.dye.linear);
            state.SetVector("_HoseTrim", style.trim.linear);
            state.SetVector("_Hose", new Vector4((int)style.pattern, style.density, gloss, style.roughness));
            state.SetFloat("_HoseDesign", (int)style.thighHighDesign);
            state.SetFloat("_HoseTop", style.Top);
            state.SetVector(HemGripProperty, hemGrip);
            state.SetVector(HemProperty, new Vector4(hemOffsets.x, hemOffsets.y, 0, 0));
            state.SetVector("_HosePressure", new Vector4(style.Rise, style.Compression, 0, 0));
            state.SetTexture("_HosePattern", style.weave ? style.weave : Texture2D.whiteTexture);
        }

        state.SetTexture("_KnitDamage", damage.texture);
        state.SetTexture("_KnitPrevious", damage.Previous);
        state.SetVector("_KnitBreak", new Vector4(RuptureAge, damage.FrontHeight, damage.Count > 1 ? 1 : 0, 0));
        state.SetFloat("_KnitEnabled", damage.Count > 0 || Active ? 1 : 0);
        state.SetVector("_KnitAnchor", hit.bind);
        state.SetVector("_KnitTravel", pull);
        ApplyBody();
        ApplyPatch();
    }

    void ApplyPatch()
    {
        state.SetVector("_KnitPull", new Vector4(radius, lift, Tension, 1));
        renderer.SetPropertyBlock(state);
    }

    public void ApplyBody()
    {
        state.SetVector("_KnitPull", new Vector4(radius, lift, Tension, 0));
        surface.body.SetReliefPalette(state);
        surface.body.renderer.SetPropertyBlock(state);
    }

    void Reserve(int candidates)
    {
        // About one welded knot per two solved triangles, plus the boundary.
        int capacity = Mathf.NextPowerOfTwo(Mathf.CeilToInt(candidates * (surface.grid.indices.Length / 6f)) + 128);
        if (nodes.Length < capacity)
        {
            nodes = new Node[capacity];
            firstEdge = new int[capacity];
        }
        if (edges.Length < capacity * 3) edges = new Edge[capacity * 3];
        if (moving.Capacity < capacity) moving.Capacity = capacity;
        if (fixedVertices.Capacity < capacity) fixedVertices.Capacity = capacity;
        if (nodeForVertex.Capacity < capacity) nodeForVertex.Capacity = capacity;
        if (usedWelds.Capacity < capacity) usedWelds.Capacity = capacity;
        int samples = candidates * surface.grid.weights.Length;
        if (tileVertices.Capacity < samples) tileVertices.Capacity = samples;
        int indices = candidates * surface.grid.indices.Length;
        if (triangles.Capacity < indices) triangles.Capacity = indices;
    }

    bool reserved;
    // Use short idle slices. An immediate touch prepares only missing tiles
    // in its own footprint and never waits for the rest of the leg.
    public void PrepareIdle()
    {
        if (!reserved)
        {
            // Typical thigh grabs cover several thousand source triangles.
            // Reuse the same capacity for smaller grabs and grow only on demand.
            Reserve(Math.Min(8000, surface.grid.TileCount));
            reserved = true;
            return;
        }
        if (preparedTiles == surface.grid.TileCount) return;
        double deadline = Time.realtimeSinceStartupAsDouble + .0015;
        do
        {
            int end = Math.Min(preparedTiles + 64, surface.grid.TileCount);
            while (preparedTiles < end) PrepareTile(surface.grid.GetTile(preparedTiles++));
        } while (preparedTiles < surface.grid.TileCount && Time.realtimeSinceStartupAsDouble < deadline);
    }

    void PrepareTile(StockingGrid.Tile tile)
    {
        if (islandForSample[tile.weldStart] != 0) return;
        var ids = surface.body.triangles;
        int a = ids[tile.triangle], b = ids[tile.triangle+1], c = ids[tile.triangle+2];
        int sample = tile.weldStart;
        foreach (var w in surface.grid.weights)
        {
            int knot = surface.grid.weld[sample];
            Vector2 uv = surface.uv[a]*w.x + surface.uv[b]*w.y + surface.uv[c]*w.z;
            var key = Vector2Int.RoundToInt(uv * 65536f);
            int id = firstIsland[knot];
            while (id != 0 && Vector2Int.RoundToInt(islands[id-1].uv * 65536f) != key)
                id = islands[id-1].next;
            if (id == 0)
            {
                islands.Add(new Island {
                    uv = uv, next = firstIsland[knot],
                    color = surface.colors[a]*w.x + surface.colors[b]*w.y + surface.colors[c]*w.z
                });
                firstIsland[knot] = id = islands.Count;
            }
            islandForSample[sample++] = id;
        }
    }

    public void Begin(StockingSurface.Hit contact)
    {
        Stop();
        hit = contact;
        radius = Mathf.Lerp(.066f, StockingGrid.MaxRadius, Mathf.InverseLerp(.10f, .69f, hit.bind.y));
        limit = radius * 1.34f * damage.Style.elasticity;
        count = edgeCount = 0;
        foreach (int key in usedWelds) weld[key] = 0;
        usedWelds.Clear();
        foreach (int tileId in selectedTiles) tileStarts[surface.grid.GetTile(tileId).triangle / 3] = 0;
        tileVertices.Clear();
        generation++;
        moving.Clear();
        fixedVertices.Clear();
        nodeForVertex.Clear();
        triangles.Clear();
        var ids = surface.body.triangles;
        Vector3 center = hit.bind;
        Vector2 gripRay = StockingDamage.Radial(hit.bind);
        float gripRadius = gripRay.magnitude, gripU = StockingDamage.U(hit.bind);
        Vector2 gripRadial = gripRay.normalized;
        float supportHeight = radius * .94f, supportWidth = radius * .75f;
        var nearby = surface.grid.Nearby(center.y);
        // Reserve from the candidate count and the baked grid density before
        // filling the shared simulation knots.
        selectedTiles.Clear();
        foreach (int tileId in nearby)
        {
            var tile = surface.grid.GetTile(tileId);
            if (tile.bounds.max.y < center.y - supportHeight ||
                tile.bounds.min.y > center.y + supportHeight)
                continue;
            if (surface.bind[ids[tile.triangle]].w * hit.bind.w >= .5f &&
                tile.bounds.SqrDistance(center) <= radius * radius)
            {
                int i = tile.triangle;
                // Radial is affine within this leg triangle. If all vertices
                // are behind the grip's half-plane, every interior knot has
                // zero influence; omit it from skinning and simulation.
                if (Vector2.Dot(gripRadial, StockingDamage.Radial(surface.bind[ids[i]])) <= 0 &&
                    Vector2.Dot(gripRadial, StockingDamage.Radial(surface.bind[ids[i + 1]])) <= 0 &&
                    Vector2.Dot(gripRadial, StockingDamage.Radial(surface.bind[ids[i + 2]])) <= 0)
                    continue;
                selectedTiles.Add(tileId);
            }
        }
        int candidates = selectedTiles.Count;
        Reserve(candidates);
        float elasticity = damage.Style.elasticity;
        foreach (int tileId in selectedTiles)
        {
            var tile = surface.grid.GetTile(tileId);
            int i = tile.triangle;
            int a = ids[i], b = ids[i + 1], c = ids[i + 2];
            var pa = surface.bind[a];
            var pb = surface.bind[b];
            var pc = surface.bind[c];
            PrepareTile(tile);
            int start = tileVertices.Count;
            tileStarts[i / 3] = start + 1;
            foreach (var w in surface.grid.weights)
            {
                int sample = tile.weldStart + tileVertices.Count - start;
                int islandId = islandForSample[sample] - 1;
                var island = islands[islandId];
                if (island.generation == generation)
                {
                    tileVertices.Add(island.vertex);
                    continue;
                }
                var bind = pa * w.x + pb * w.y + pc * w.z;
                Vector3 p = bind;
                int key = surface.grid.weld[sample];
                int index = weld[key] - 1;
                if (index < 0)
                {
                    index = count++;
                    if (count > nodes.Length)
                    {
                        Array.Resize(ref nodes, count * 2);
                        Array.Resize(ref firstEdge, count * 2);
                    }
                    weld[key] = index + 1;
                    usedWelds.Add(key);
                    Vector2 radial = StockingDamage.Radial(bind);
                    // Measure along the cloth, not through the leg. Leave a broad
                    // shoulder around the fingertip so the lifted cloth rejoins
                    // the leg gradually; the far side stays attached.
                    float du = Mathf.Abs(Mathf.Repeat(StockingDamage.U(bind) - gripU + .5f, 1) - .5f);
                    float arc = du * (2 * Mathf.PI) * .5f * (gripRadius + radial.magnitude);
                    float across = arc / supportWidth, along = (p.y - center.y) / supportHeight;
                    // A flattened instep can put different points at the same
                    // angle and height. Bound the falloff in 3D there as well.
                    float finger = Vector3.Distance(p, center) / radius;
                    float d = Mathf.Max(finger, Mathf.Sqrt(across * across + along * along));
                    float facing = Vector2.Dot(gripRadial, radial.normalized);
                    float sideWeight = Mathf.SmoothStep(0, 1, Mathf.InverseLerp(.02f, .55f, facing));
                    float influence = (1 - Mathf.SmoothStep(0, 1, Mathf.Clamp01(d))) * sideWeight;
                    firstEdge[index] = -1;
                    // A rounded contact pad spreads the load over several courses.
                    float grip = (1 - Mathf.SmoothStep(0, 1, (finger - .035f) / .175f)) * sideWeight;
                    nodes[index] = new Node
                    {
                        triangle = i,
                        bind = p,
                        bary = w,
                        hole = damage.Open(bind),
                        influence = influence,
                        contact = Mathf.Clamp01(12 * influence),
                        grip = grip,
                        spring = (275 + 225 * influence) / elasticity + 1750 * grip,
                        drag = 30 + 8 * influence + 31 * grip
                    };
                }

                island.generation = generation;
                island.vertex = moving.Count;
                islands[islandId] = island;
                tileVertices.Add(moving.Count);
                nodeForVertex.Add(index);
                fixedVertices.Add(new FixedVertex { uv = island.uv, bind = bind });
                moving.Add(new MovingVertex { position = p, color = island.color });
            }

            var grid = surface.grid.indices;
            for (int j = 0; j < grid.Length; j += 3)
            {
                int x = tileVertices[start + grid[j]], y = tileVertices[start + grid[j + 1]], z = tileVertices[start + grid[j + 2]];
                if (nodes[nodeForVertex[x]].influence + nodes[nodeForVertex[y]].influence + nodes[nodeForVertex[z]].influence <= 0)
                    continue;
                triangles.Add(x);
                triangles.Add(y);
                triangles.Add(z);
                Link(x, y);
                Link(y, z);
                Link(z, x);
            }
        }

        mesh.Clear(false);
        mesh.SetVertexBufferParams(moving.Count, Layout);
        mesh.SetVertexBufferData(fixedVertices, 0, 0, moving.Count, 1);
        mesh.SetTriangles(triangles, 0, false);
        PrepareTransfer();
        Held = true;
        patch.SetActive(true);
        clock = elapsed = 0;
        // The interaction update follows the animated body and solves this frame.
        // Running it here too doubled the first frame's skinning and mesh uploads.
    }

    void PrepareTransfer()
    {
        if (!transferTexture)
        {
            int pixels = TransferSize * TransferSize;
            transferPixels = new byte[pixels];
            transferMarks = new int[pixels];
            transferSamples = new TransferSample[pixels];
            transferTexture = new Texture2D(TransferSize, TransferSize, TextureFormat.R8, false, true)
            {
                name = "Moving knit ownership", filterMode = FilterMode.Bilinear,
                wrapModeU = TextureWrapMode.Repeat, wrapModeV = TextureWrapMode.Clamp
            };
            transferTexture.SetPixelData(transferPixels, 0);
            transferTexture.Apply(false, false);
            state.SetTexture(TransferProperty, transferTexture);
        }
        if (transferPoints.Length < count)
        {
            int capacity = Mathf.NextPowerOfTwo(count);
            Array.Resize(ref transferPoints, capacity);
            Array.Resize(ref transferDeltas, capacity);
        }
        float originU = StockingDamage.U(hit.bind);
        float minY = hit.bind.y - radius - .012f, inverseHeight = 1f / (2 * (radius + .012f));
        state.SetVector(TransferRectProperty, new Vector4(originU, minY, 1, inverseHeight));
        for (int i = 0; i < count; i++)
        {
            Vector3 p = nodes[i].bind;
            float u = StockingDamage.U(new Vector4(p.x, p.y, p.z, hit.bind.w));
            transferPoints[i] = new Vector2(
                Mathf.Repeat(u - originU + .5f, 1) * TransferSize - .5f,
                (p.y - minY) * inverseHeight * TransferSize - .5f);
        }
        transferCount = 0;
        transferMaxDistance = 0;
        if (++transferGeneration == int.MaxValue)
        {
            Array.Clear(transferMarks, 0, transferMarks.Length);
            transferGeneration = 1;
        }
        // Cache the source triangle and barycentrics per texel once per grab.
        // Updating coverage then visits each covered texel only once per frame.
        for (int i = 0; i < triangles.Count; i += 3)
            RasterTransfer(nodeForVertex[triangles[i]], nodeForVertex[triangles[i + 1]], nodeForVertex[triangles[i + 2]]);
    }

    void RasterTransfer(int a, int b, int c)
    {
        Vector2 p = transferPoints[a], q = transferPoints[b], r = transferPoints[c];
        q.x -= Mathf.Round((q.x - p.x) / TransferSize) * TransferSize;
        r.x -= Mathf.Round((r.x - p.x) / TransferSize) * TransferSize;
        float ex = q.x - p.x, ey = q.y - p.y, fx = r.x - p.x, fy = r.y - p.y;
        float det = ex * fy - ey * fx;
        if (Mathf.Abs(det) < .000001f) return;
        float inverse = 1f / det;
        int left = Mathf.CeilToInt(Mathf.Min(p.x, Mathf.Min(q.x, r.x)));
        int right = Mathf.FloorToInt(Mathf.Max(p.x, Mathf.Max(q.x, r.x)));
        int bottom = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(p.y, Mathf.Min(q.y, r.y))));
        int top = Mathf.Min(TransferSize - 1, Mathf.FloorToInt(Mathf.Max(p.y, Mathf.Max(q.y, r.y))));
        for (int y = bottom; y <= top; y++)
            for (int x = left; x <= right; x++)
            {
                int pixel = y * TransferSize + (x & (TransferSize - 1));
                if (transferMarks[pixel] == transferGeneration) continue;
                float dx = x - p.x, dy = y - p.y;
                float u = (dx * fy - dy * fx) * inverse;
                float v = (ex * dy - ey * dx) * inverse;
                if (u < -.00001f || v < -.00001f || u + v > 1.00001f) continue;
                u = Mathf.Clamp01(u);
                v = Mathf.Clamp(v, 0, 1 - u);
                transferSamples[transferCount++] = new TransferSample
                    { pixel = pixel, a = a, b = b, c = c, u = u, v = v };
                transferMarks[pixel] = transferGeneration;
            }
    }

    void UpdateTransfer()
    {
        Array.Clear(transferPixels, 0, transferPixels.Length);
        float maxSquared = 0;
        for (int i = 0; i < count; i++)
        {
            ref Node n = ref nodes[i];
            // The tiny anti-z-fighting pad is not physical separation.
            Vector3 delta = n.position - n.rest - n.normal * SkinGap;
            transferDeltas[i] = delta;
            maxSquared = Mathf.Max(maxSquared, delta.sqrMagnitude);
        }
        transferMaxDistance = Mathf.Sqrt(maxSquared);
        bool occupied = false;
        for (int i = 0; i < transferCount; i++)
        {
            ref TransferSample sample = ref transferSamples[i];
            Vector3 a = transferDeltas[sample.a], b = transferDeltas[sample.b], c = transferDeltas[sample.c];
            float x = a.x + (b.x - a.x) * sample.u + (c.x - a.x) * sample.v;
            float y = a.y + (b.y - a.y) * sample.u + (c.y - a.y) * sample.v;
            float z = a.z + (b.z - a.z) * sample.u + (c.z - a.z) * sample.v;
            float squared = x * x + y * y + z * z;
            if (squared <= .00015f * .00015f) continue;
            // Feather the hand-off to the lifted layer over several courses.
            // A near-binary transfer leaves a dark ellipse at grazing angles.
            const float fullLift = .007f;
            float t = squared >= fullLift * fullLift ? 1 :
                (Mathf.Sqrt(squared) - .00015f) / (fullLift - .00015f);
            byte value = (byte)Mathf.RoundToInt(255 * t * t * (3 - 2 * t));
            transferPixels[sample.pixel] = value;
            occupied |= value != 0;
        }
        state.SetFloat(TransferActiveProperty, occupied ? 1 : 0);
        if (!occupied) return;
        transferTexture.SetPixelData(transferPixels, 0);
        transferTexture.Apply(false, false);
    }

    void Link(int x, int y)
    {
        int a = nodeForVertex[x], b = nodeForVertex[y];
        if (nodes[a].hole || nodes[b].hole || a == b)
            return;
        // Each welded knot has only a few outgoing edges. Keep their insertion
        // order in the solver but deduplicate locally, without hashing every side.
        int owner = Math.Min(a, b);
        for (int i = firstEdge[owner]; i >= 0; i = edges[i].next)
            if (edges[i].a == a && edges[i].b == b || edges[i].a == b && edges[i].b == a)
                return;
        if (edgeCount == edges.Length)
            Array.Resize(ref edges, edgeCount * 2);
        edges[edgeCount] = new Edge { a = a, b = b, next = firstEdge[owner] };
        firstEdge[owner] = edgeCount++;

    }

    struct SkinSample : IEquatable<SkinSample>
    {
        public Matrix4x4 transform;
        public Vector2 hemOffsets;
        public Vector4 hemGrip;
        public HosieryStyle style;
        public float release, rise, compression, top;
        public int generation, revision;
        public bool hasHem;
        public bool Equals(SkinSample other) =>
            transform.Equals(other.transform) && hemOffsets.Equals(other.hemOffsets) &&
            hemGrip.Equals(other.hemGrip) && ReferenceEquals(style, other.style) &&
            release == other.release && rise == other.rise && compression == other.compression &&
            top == other.top && generation == other.generation && revision == other.revision &&
            hasHem == other.hasHem;
    }
    bool staticSkinReady;
    SkinSample sampledSkin;

    public void Follow(bool staticPose = false)
    {
        // Cache only fixed skin inputs, including stable old tears. The cloth
        // solver and pointer response still run every frame. Recovery and pose
        // changes always resample; a relaxing hem also invalidates intact cloth.
        bool canCache = staticPose && Held && !rupturing;
        SkinSample current = default;
        if (canCache)
        {
            var style = damage.Style;
            current = new SkinSample
            {
                transform = surface.Space.localToWorldMatrix,
                hemOffsets = hemOffsets, hemGrip = hemGrip, style = style,
                release = release, rise = style.Rise, compression = style.Compression,
                top = style.Top, hasHem = style.HasHem,
                generation = generation, revision = damage.Revision
            };
            if (staticSkinReady && sampledSkin.Equals(current)) return;
        }
        staticSkinReady = false;

        surface.body.BeginSample();
        foreach (int tileId in selectedTiles)
            surface.body.SampleTriangle(surface.grid.GetTile(tileId).triangle);
        for (int i = 0; i < count; i++)
        {
            ref Node n = ref nodes[i];
            n.rest = surface.Point(n.triangle, n.bary, surface.body.positions);
            n.normal = surface.Point(n.triangle, n.bary, surface.body.normals).normalized;
        }

        for (int i = 0; i < edgeCount; i++)
        {
            ref Edge e = ref edges[i];
            e.rest = nodes[e.b].rest - nodes[e.a].rest;
            e.length = e.rest.magnitude;
            e.inverseLength = 1f / Mathf.Max(e.length, .0005f);
        }
        // Commit after sampling, never after Tick/Sync has advanced the skin.
        if (canCache)
        {
            sampledSkin = current;
            staticSkinReady = true;
        }
    }

    public bool Pull(Vector3 worldDelta, float handDistance, float dt)
    {
        Vector3 normal = Normal;
        // The leg can brace against the tug while the pointer is still.
        // That secondary motion must not push a held pinch past failure.
        float distance = Mathf.Min(handDistance, worldDelta.magnitude);
        // Measure increasing cloth extension, so pauses and cursor jitter do
        // not accumulate damage. A short time filter makes a hard tug distinct
        // from slowly reaching the same break distance.
        float interval = Mathf.Max(dt, .001f);
        float outwardRate = Mathf.Max(0, distance - lastPullDistance) / (interval * Mathf.Max(limit, .001f));
        lastPullDistance = distance;
        loadingRate = Mathf.Lerp(loadingRate, outwardRate, 1 - Mathf.Exp(-interval / .05f));
        Tension = RelativeTension(distance);
        // The pinch follows small motions, then progressively resists the hand.
        float compliance = 1f / Mathf.Sqrt(1f + 1.82f * Tension * Tension);
        Vector3 drag = Vector3.ClampMagnitude(worldDelta, handDistance) * compliance;
        // Start at the picked point. Blend in the small pinch lift over the
        // first centimetre so a stationary press does not move the cursor.
        float liftBias = .0035f * Mathf.SmoothStep(0,1,distance/.013f);
        float outward = Vector3.Dot(drag, normal);
        Vector3 tangent = drag - normal * outward;
        // An outward pull already lifts the fabric. Sideways sweeps need
        // clearance to bend back to the skin without folding through it.
        float height = Mathf.Max(0, outward) + liftBias + .42f * tangent.magnitude;
        Vector3 delta = tangent * (1 - .19f * Mathf.Clamp01(Tension)) + normal * height;
        pull = Vector3.ClampMagnitude(surface.Space.InverseTransformVector(delta), limit * 1.26f);
        if (Tension < 1)
            return false;
        // Speed changes the extent of a tear only after the normal strength
        // threshold is reached. A quick, shallow touch cannot punch a hole.
        float impact = Mathf.SmoothStep(0, 1, Mathf.InverseLerp(.65f, 7.5f, loadingRate));
        float excess = Mathf.Clamp01((Tension - 1) * 2);
        float severity = Mathf.Clamp01(.08f + .70f * impact + .16f * strain + .12f * excess);
        damage.Tear(hit.bind, surface.Space.InverseTransformVector(worldDelta), severity);
        Release();
        rupturing = true;
        // Fail loaded courses from the pinch outwards. Each node loses its
        // grip and edge tension at its own time, then springs back to the leg.
        int ruptureSeed = damage.Tears[damage.Count - 1].noiseSeed;
        for (int i = 0; i < count; i++)
        {
            ref Node n = ref nodes[i];
            Vector3 rest = n.bind;
            float distanceAlong = Mathf.Abs(rest.y - hit.bind.y) / damage.FrontHeight;
            n.failure = .045f + .16f * Mathf.Clamp01(distanceAlong) + .022f * TearProfile.Random01(Mathf.FloorToInt(rest.y * 410), ruptureSeed);
            Vector4 anchor = new Vector4(rest.x, rest.y, rest.z, hit.bind.w);
            n.hole = damage.Open(anchor);
        }

        Sync();
        return true;
    }

    public void Release()
    {
        staticSkinReady = false;
        Held = false;
        elapsed = 0;
    }

    public void Stop()
    {
        staticSkinReady = false;
        Held = false;
        rupturing = false;
        release = lift = Tension = strain = 0;
        lastPullDistance = loadingRate = 0;
        transferMaxDistance = 0;
        state.SetFloat(TransferActiveProperty, 0);
        pull = Vector3.zero;
        if (patch)
            patch.SetActive(false);
        Sync();
    }

    readonly Vector3[, ] joints = new Vector3[2, 3];
    readonly Vector3[] lower = new Vector3[2], upper = new Vector3[2];
    Vector3 OutsideLeg(Vector3 p, int side, int segment)
    {
        Vector3 a = joints[side, segment], axis = joints[side, segment + 1] - a;
        float t = Mathf.Clamp01(Vector3.Dot(p - a, axis) / axis.sqrMagnitude);
        Vector3 center = a + t * axis, d = p - center;
        float r = segment == 0 ? Mathf.Lerp(.057f, .034f, t) : Mathf.Lerp(.033f, .018f, t) + .012f * 4 * t * (1 - t);
        return d.sqrMagnitude < r * r ? center + d.normalized * r : p;
    }

    void Simulate()
    {
        float elasticity = damage.Style.elasticity;
        float time = elapsed - clock + Step;
        int opposite = hit.bind.w > 0 ? 0 : 1;
        for (int i = 0; i < count; i++)
        {
            ref Node n = ref nodes[i];
            // Smoothly unload neighbouring knots to avoid spikes between courses.
            if (n.influence < .008f)
                continue;
            n.load = Held ? 1 : rupturing ? 1 - Mathf.SmoothStep(0, 1, Mathf.InverseLerp(n.failure - .04f, n.failure + .065f, time)) : 0;
            float spring = Held ? n.spring : Mathf.Lerp(420 / elasticity, n.spring, n.load);
            float travel = n.load * n.travel;
            float drag = Held ? n.drag : Mathf.Lerp(24, n.drag, n.load);
            n.force.x = (pull.x * travel - n.offset.x) * spring - n.velocity.x * drag;
            n.force.y = (pull.y * travel - n.offset.y) * spring - n.velocity.y * drag;
            n.force.z = (pull.z * travel - n.offset.z) * spring - n.velocity.z * drag;
        }

        float peakStretch = 0;
        for (int i = 0; i < edgeCount; i++)
        {
            ref Edge e = ref edges[i];
            ref Node a = ref nodes[e.a];
            ref Node b = ref nodes[e.b];
            float connection = rupturing ? Mathf.Min(a.hole ? a.load : 1, b.hole ? b.load : 1) : 1;
            if (connection <= 0)
                continue;
            // Cache the displacement difference for both stretch and bending.
            // Avoid temporary Vector3 operators in the innermost 120 Hz loop.
            float dx = b.offset.x - a.offset.x, dy = b.offset.y - a.offset.y, dz = b.offset.z - a.offset.z;
            float x = e.rest.x + dx, y = e.rest.y + dy, z = e.rest.z + dz;
            float length = Mathf.Max(.00001f, Mathf.Sqrt(x * x + y * y + z * z));
            if (e.length > .001f)
                peakStretch = Mathf.Max(peakStretch, length * e.inverseLength - 1);
            float stretch = (length - e.length) / length * (length > e.length ? 625 : 135);
            float fx = (x * stretch + dx * 26) * connection;
            float fy = (y * stretch + dy * 26) * connection;
            float fz = (z * stretch + dz * 26) * connection;
            a.force.x += fx;
            a.force.y += fy;
            a.force.z += fz;
            b.force.x -= fx;
            b.force.y -= fy;
            b.force.z -= fz;
        }

        strain = Mathf.Lerp(strain, Mathf.Clamp01(peakStretch * .4f), .14f);
        for (int i = 0; i < count; i++)
        {
            ref Node n = ref nodes[i];
            if (n.influence < .008f)
                continue;
            Vector3 next;
            next.x = n.offset.x + (n.velocity.x + n.force.x * Step) * Step;
            next.y = n.offset.y + (n.velocity.y + n.force.y * Step) * Step;
            next.z = n.offset.z + (n.velocity.z + n.force.z * Step) * Step;
            float penetration = Mathf.Min(0, next.x*n.normal.x + next.y*n.normal.y + next.z*n.normal.z);
            Vector3 p;
            p.x = n.rest.x + (next.x - n.normal.x * penetration);
            p.y = n.rest.y + (next.y - n.normal.y * penetration);
            p.z = n.rest.z + (next.z - n.normal.z * penetration);
            // Most samples cannot reach the opposite leg. Avoid passing vectors
            // across two function boundaries unless a capsule box contains p.
            if (p.x >= lower[0].x && p.x <= upper[0].x && p.y >= lower[0].y && p.y <= upper[0].y && p.z >= lower[0].z && p.z <= upper[0].z)
                p = OutsideLeg(p, opposite, 0);
            if (p.x >= lower[1].x && p.x <= upper[1].x && p.y >= lower[1].y && p.y <= upper[1].y && p.z >= lower[1].z && p.z <= upper[1].z)
                p = OutsideLeg(p, opposite, 1);
            next.x = (p.x - n.rest.x) * n.contact;
            next.y = (p.y - n.rest.y) * n.contact;
            next.z = (p.z - n.rest.z) * n.contact;
            n.velocity.x = (next.x - n.offset.x) / Step;
            n.velocity.y = (next.y - n.offset.y) / Step;
            n.velocity.z = (next.z - n.offset.z) / Step;
            // Return a little normal velocity on first contact. Dissipate
            // shear at the skin so the fabric doesn't slide or chatter.
            if (!Held && penetration < 0 && n.load <= 0)
            {
                float incoming = Vector3.Dot(n.velocity, n.normal);
                if (incoming < -.025f)
                    n.velocity = .64f * n.velocity - .84f * incoming * n.normal;
            }
            n.offset = next;
        }
    }

    // The spring constraint precedes wrinkle generation and smoothing. Sliding
    // along an authored normal's tangent can still cut into the real surface.
    // Correct the final mesh only: don't feed this clearance into spring energy,
    // the tear threshold or the next frame's hand displacement.
    static void ResolveContact(ref Node n)
    {
        float areaSq = n.restNormal.sqrMagnitude;
        if (areaSq < 1e-20f) return;
        Vector3 normal = n.restNormal / Mathf.Sqrt(areaSq);
        if (Vector3.Dot(normal, n.normal) < 0) normal = -normal;
        Vector3 motion = n.position - n.rest - n.normal * SkinGap;
        float height = Vector3.Dot(motion, normal);
        // A small allowance for local curvature grows with tangential travel.
        // It vanishes at rest and never inflates already lifted fabric.
        const float slope = .08f;
        float lateralSq = motion.sqrMagnitude - height * height;
        if (height >= 0 && height * height >= slope * slope * lateralSq) return;
        float clearance = Mathf.Min(.002f, slope * Mathf.Sqrt(Mathf.Max(0, lateralSq)));
        if (height < clearance)
            n.position += normal * (clearance - height);
    }

    // Adjacent triangles share welded nodes. Accumulate the area-weighted normal
    // directly, avoiding six position lookups and temporary vector sums.
    static float Accumulate(in Vector3 a, in Vector3 b, in Vector3 c, ref Vector3 na, ref Vector3 nb, ref Vector3 nc)
    {
        float bx = b.x-a.x, by = b.y-a.y, bz = b.z-a.z;
        float cx = c.x-a.x, cy = c.y-a.y, cz = c.z-a.z;
        float x = by*cz-bz*cy, y = bz*cx-bx*cz, z = bx*cy-by*cx;
        na.x += x; na.y += y; na.z += z;
        nb.x += x; nb.y += y; nb.z += z;
        nc.x += x; nc.y += y; nc.z += z;
        return Mathf.Sqrt(x*x + y*y + z*z);
    }

    // Rotate the authored normal along the shortest arc between area normals.
    // Only the antiparallel case needs Unity's choice of a perpendicular axis.
    static Vector3 Transport(Vector3 from, Vector3 to, Vector3 normal)
    {
        float product = Mathf.Sqrt(from.sqrMagnitude * to.sqrMagnitude);
        float sum = product + Vector3.Dot(from, to);
        if (sum < product * .0001f)
            return Quaternion.FromToRotation(from, to) * normal;
        Vector3 axis = Vector3.Cross(from, to);
        Vector3 cross = Vector3.Cross(axis, normal);
        return normal + (cross + Vector3.Cross(axis, cross) / sum) / product;
    }

    public void Tick(float dt)
    {
        if (!Active)
            return;
        elapsed += dt;
        float settleAt = rupturing ? .68f : .48f;
        if (!Held && elapsed > settleAt && transferMaxDistance <= .00015f)
        {
            Stop();
            return;
        }

        for (int s = 0; s < 2; s++)
            for (int j = 0; j < 3; j++)
                joints[s, j] = surface.Space.InverseTransformPoint(legs[s, j].position);
        int opposite = hit.bind.w > 0 ? 0 : 1;
        for (int j = 0; j < 2; j++)
        {
            var bounds = new Bounds(joints[opposite, j], Vector3.zero);
            bounds.Encapsulate(joints[opposite, j + 1]);
            bounds.Expand(.116f); // Twice the maximum capsule radius.
            lower[j] = bounds.min;
            upper[j] = bounds.max;
        }
        Vector3 anchor = surface.Point(hit.triangle, hit.bary, surface.body.positions);
        Vector3 axis = surface.Point(hit.triangle, hit.bary, surface.body.normals).normalized;
        Vector3 direction = Vector3.ProjectOnPlane(pull, axis).normalized;
        Vector3 across = Vector3.Cross(axis, direction);
        for (int i = 0; i < count; i++)
        {
            ref Node n = ref nodes[i];
            if (n.influence <= 0) continue;
            float along = n.along = Vector3.Dot(n.rest - anchor, direction) / radius;
            // Keep displacement continuous from the finger pad into the
            // shoulder, with extra slack carried ahead of a sideways tug.
            float falloff = n.influence * (.31f + .53f * n.influence);
            n.travel = Mathf.Lerp(Mathf.Clamp01(falloff * (1 + .28f * along)), 1, n.grip);
        }

        // Keep dragging responsive on slow frames. Release needs the full budget
        // so the yarn failure times stay aligned with the recoil and sound.
        clock += dt;
        int budget = Held ? 3 : 6;
        if (clock >= Step * (budget + 1))
            clock = Step * budget + clock % Step;
        while (clock >= Step)
        {
            Simulate();
            clock -= Step;
        }

        float recovery = Mathf.Max(0, elapsed - (rupturing ? .15f : 0));
        if (!Held && recovery > 0)
            Tension *= Mathf.Exp(-12 * dt);
        lift = Held ? Mathf.Clamp01(elapsed * 22) : Mathf.Exp(-11 * recovery);
        for (int i = 0; i < count; i++)
        {
            ref Node n = ref nodes[i];
            n.renderNormal = n.restNormal = n.neighbourOffset = Vector3.zero;
            n.area = n.restArea = 0;
            n.neighbourWeight = 0;
            if (n.influence <= 0)
            {
                n.position = n.rest + n.normal * SkinGap;
                continue;
            }

            Vector3 v = n.rest - anchor;
            // Fan the ridges out from the pinch. Gather more material on the slack side.
            float along = n.along;
            float lateral = Vector3.Dot(v, across) / radius;
            float phase = lateral * 15 / (.46f + Mathf.Abs(along)) + 1.65f * along;
            float ridges = .50f + .36f * Mathf.Sin(phase) + .14f * Mathf.Sin(1.69f * phase + 1.2f);
            float slack = Mathf.SmoothStep(0, 1, .5f + along);
            float shoulder = 4 * n.influence * (1 - n.influence);
            float gathered = shoulder * (1 - n.grip) * Mathf.Min(1, Tension);
            float fold = (.0017f + .0026f * slack) * gathered * ridges;
            // Share the actual fold phase with the shader. Courses crowd
            // together in a trough and open up at the crest.
            n.crease = (1 - 2 * ridges) * gathered * (.55f + .45f * slack);
            n.position = n.rest + n.offset + n.normal * (SkinGap + fold);
        }

        // Smooth displacement only, so uneven triangle sizes do not flatten the leg.
        // Disconnected yarn never shares a smoothing stencil across a tear.
        for (int i = 0; i < edgeCount; i++)
        {
            ref Edge edge = ref edges[i];
            ref Node a = ref nodes[edge.a];
            ref Node b = ref nodes[edge.b];
            float weight = edge.inverseLength;
            if (rupturing)
                weight *= Mathf.Min(a.hole ? a.load : 1, b.hole ? b.load : 1);
            float dx = ((b.position.x - b.rest.x) - (a.position.x - a.rest.x)) * weight;
            a.neighbourOffset.x += dx;
            b.neighbourOffset.x -= dx;
            float dy = ((b.position.y - b.rest.y) - (a.position.y - a.rest.y)) * weight;
            a.neighbourOffset.y += dy;
            b.neighbourOffset.y -= dy;
            float dz = ((b.position.z - b.rest.z) - (a.position.z - a.rest.z)) * weight;
            a.neighbourOffset.z += dz;
            b.neighbourOffset.z -= dz;
            a.neighbourWeight += weight;
            b.neighbourWeight += weight;
        }

        // Reuse the area normals needed for shading to measure contact against
        // the posed triangles, independent of the artist's smoothed normals.
        for (int i = 0; i < triangles.Count; i += 3)
        {
            int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
            ref Node na = ref nodes[nodeForVertex[a]];
            ref Node nb = ref nodes[nodeForVertex[b]];
            ref Node nc = ref nodes[nodeForVertex[c]];
            float restArea = Accumulate(na.rest, nb.rest, nc.rest, ref na.restNormal, ref nb.restNormal, ref nc.restNormal);
            na.restArea += restArea;
            nb.restArea += restArea;
            nc.restArea += restArea;
        }

        for (int i = 0; i < count; i++)
        {
            ref Node n = ref nodes[i];
            if (n.neighbourWeight > 0)
                n.position += n.neighbourOffset * (.46f * n.contact * (1 - n.grip) / n.neighbourWeight);
            if (n.influence > 0) ResolveContact(ref n);
        }

        // Return the geometry before releasing its source coverage. This also
        // closes a residual contact constraint without flashing the old motif.
        if (!Held && elapsed > settleAt)
        {
            float returning = 1 - Mathf.SmoothStep(0, 1, (elapsed - settleAt) / .24f);
            for (int i = 0; i < count; i++)
            {
                ref Node n = ref nodes[i];
                Vector3 rest = n.rest + n.normal * SkinGap;
                n.position = rest + (n.position - rest) * returning;
            }
        }

        // Weld shading across atlas seams and blend into the original silhouette.
        for (int i = 0; i < triangles.Count; i += 3)
        {
            int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
            ref Node na = ref nodes[nodeForVertex[a]];
            ref Node nb = ref nodes[nodeForVertex[b]];
            ref Node nc = ref nodes[nodeForVertex[c]];
            float area = Accumulate(na.position, nb.position, nc.position, ref na.renderNormal, ref nb.renderNormal, ref nc.renderNormal);
            na.area += area;
            nb.area += area;
            nc.area += area;
        }

        float total = 0;
        actualPin = Vector3.zero;
        for (int i = 0; i < count; i++)
        {
            ref Node n = ref nodes[i];
            // Transport the authored smooth normal by the change in surface orientation.
            // At zero strain this exactly matches the skin, including at the patch boundary.
            Vector3 deformed = n.normal;
            if (n.influence > 0 && n.restNormal.sqrMagnitude > 1e-20f && n.renderNormal.sqrMagnitude > 1e-20f)
                deformed = Transport(n.restNormal, n.renderNormal, n.normal);
            n.renderNormal = Vector3.Lerp(n.normal, deformed, Mathf.Clamp01(n.influence * 4)).normalized;
            n.extension = Mathf.Clamp01(1 - n.restArea / Mathf.Max(n.area, .00000001f));
            actualPin += (n.rest + n.offset) * n.grip;
            total += n.grip;
        }

        actualPin = total > 0 ? actualPin / total : anchor;

        // Use the solved separation, so a stationary click leaves the old
        // indentation intact and pressure returns as the cloth springs back.
        Vector3 travel = actualPin - anchor;
        float separation = Mathf.Max(0, Vector3.Dot(travel, axis));
        float clearance = Mathf.Lerp(separation, travel.magnitude, .42f);
        float detached = Mathf.SmoothStep(0, 1, Mathf.InverseLerp(.005f, radius * .34f, clearance));
        float targetRelease = .98f * detached;
        float rate = targetRelease > release ? 32f : 16f;
        release = Mathf.Lerp(release, targetRelease, 1 - Mathf.Exp(-rate * dt));
        if (Mathf.Abs(release - targetRelease) < .0005f)
            release = targetRelease;
        for (int i = 0; i < moving.Count; i++)
        {
            ref Node n = ref nodes[nodeForVertex[i]];
            var vertex = moving[i];
            vertex.position = n.position;
            vertex.normal = n.renderNormal;
            vertex.color.b = n.extension;
            vertex.color.a = n.crease;
            moving[i] = vertex;
        }
        mesh.SetVertexBufferData(moving, 0, 0, moving.Count, 0, MeshUpdateFlags.DontRecalculateBounds);
        mesh.RecalculateBounds();
        UpdateTransfer();
        Sync();
    }

    public void Dispose()
    {
        surface.body.DisposeRelief();
        if (surface.body.renderer)
            surface.body.renderer.SetPropertyBlock(null);
        if (patch)
            UnityEngine.Object.Destroy(patch);
        UnityEngine.Object.Destroy(material);
        UnityEngine.Object.Destroy(mesh);
        if (transferTexture) UnityEngine.Object.Destroy(transferTexture);
    }
}
