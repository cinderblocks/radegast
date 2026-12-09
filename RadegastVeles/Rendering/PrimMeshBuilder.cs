/*
 * Radegast Metaverse Client
 * Copyright (c) 2026, Sjofn LLC
 * All rights reserved.
 *
 * Radegast is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Lesser General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU Lesser General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 */

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using LibreMetaverse.Materials;
using LibreMetaverse;
using LibreMetaverse.Assets;
using LibreMetaverse.Rendering;
using Microsoft.Extensions.Logging;
using Radegast.Veles.Core;
using SkiaSharp;
using Quaternion   = System.Numerics.Quaternion;
using Vector2      = System.Numerics.Vector2;
using Vector3      = System.Numerics.Vector3;
using Vector4      = System.Numerics.Vector4;

namespace Radegast.Veles.Rendering;

/// <summary>
/// Shared tessellation + texture pipeline used by prim and HUD viewers.
/// Converts a linkset of <see cref="Primitive"/> objects into a
/// <see cref="PrimRenderSubmission"/> ready for <see cref="VkViewportControl.Submit"/>.
/// </summary>
internal sealed class PrimMeshBuilder(GridClient client)
{
    private readonly MeshFoundry _mesher = new();

    // Bounded so a long-running session doesn't accumulate one entry per material/PBR
    // UUID ever seen; these are small metadata objects, not textures, so a generous
    // capacity is cheap. The outer locks still make each read-modify-write block atomic
    // even though LruCache also has its own internal lock (harmless double-locking).
    private readonly LruCache<UUID, LegacyMaterial?> _materialCache     = new(4096);
    private readonly object                          _materialCacheLock = new();

    private readonly LruCache<UUID, AssetMaterial?>  _pbrCache     = new(4096);
    private readonly object                          _pbrCacheLock = new();

    // ── Decoded-mesh cache ────────────────────────────────────────────────────────
    // Mesh assets are immutable per UUID, so geometry decoded at a given level of detail is
    // shared process-wide across linksets, attachments, and builder instances. TransformTexCoords mutates face.Vertices in place during face packing,
    // so cached meshes are NEVER handed out directly — every consumer gets a per-prim
    // clone with fresh Vertices lists (Indices/Weights/TexCoords1/SkinData stay shared;
    // nothing downstream mutates them).
    private readonly record struct MeshKey(UUID AssetId, DetailLevel Lod);
    private sealed record CachedMesh(MeshKey Key, FacetedMesh Mesh, int VertexCount);

    private static readonly object MeshCacheLock = new();
    private static readonly Dictionary<MeshKey, LinkedListNode<CachedMesh>> MeshCache = new();
    private static readonly LinkedList<CachedMesh> MeshCacheLru = new(); // head = most recently used
    private static long _meshCacheVertexTotal;
    private static long _meshCacheMaxVertices = DefaultMeshCacheMaxVertices;

    /// <summary>Default decoded-mesh cache budget (~1.5 M vertices, roughly 100–250 MB worst case).</summary>
    public const long DefaultMeshCacheMaxVertices = 1_500_000;

    /// <summary>
    /// Total vertex budget for the decoded-mesh cache. Lowered by low-memory mode;
    /// shrinking it evicts immediately.
    /// </summary>
    public static long MeshCacheMaxVertices
    {
        get { lock (MeshCacheLock) return _meshCacheMaxVertices; }
        set
        {
            lock (MeshCacheLock)
            {
                _meshCacheMaxVertices = Math.Max(0, value);
                EvictMeshCacheOverBudgetLocked();
            }
        }
    }

    // In-flight mesh fetch+decode tasks keyed by asset id, so N prims referencing the
    // same mesh share one download and one decode instead of racing N of each.
    // Lazy wrapper: GetOrAdd may call the factory more than once under race, but only
    // the stored Lazy ever executes, so exactly one download runs per asset id.
    private static readonly ConcurrentDictionary<MeshKey, Lazy<Task<FacetedMesh?>>> MeshFetchInflight = new();

    private static long _meshCacheHits, _meshCacheMisses;
    /// <summary>Decoded-mesh cache hits since process start (telemetry).</summary>
    public static long MeshCacheHits => Interlocked.Read(ref _meshCacheHits);
    /// <summary>Decoded-mesh cache misses since process start (telemetry).</summary>
    public static long MeshCacheMisses => Interlocked.Read(ref _meshCacheMisses);

    private static bool TryGetCachedMesh(UUID assetId, DetailLevel lod, out FacetedMesh mesh)
    {
        lock (MeshCacheLock)
        {
            if (MeshCache.TryGetValue(new MeshKey(assetId, lod), out var node))
            {
                MeshCacheLru.Remove(node);
                MeshCacheLru.AddFirst(node);
                mesh = node.Value.Mesh;
                Interlocked.Increment(ref _meshCacheHits);
                return true;
            }
        }
        Interlocked.Increment(ref _meshCacheMisses);
        mesh = null!;
        return false;
    }

    /// <summary>
    /// Non-mutating peek at the decoded-mesh cache's known vertex count for
    /// <paramref name="assetId"/> — used by <see cref="AvatarComplexityEstimator"/> to
    /// opportunistically refine a mesh-prim's cost estimate when its asset happens to
    /// already be decoded (e.g. a common mesh worn by several nearby avatars). Unlike
    /// <see cref="TryGetCachedMesh"/> this deliberately does not touch LRU order or the
    /// hit/miss counters, and must never influence eviction ordering or telemetry.
    /// </summary>
    public static bool TryPeekCachedMeshVertexCount(UUID assetId, out int vertexCount)
    {
        lock (MeshCacheLock)
        {
            if (MeshCache.TryGetValue(new MeshKey(assetId, DetailLevel.Highest), out var node))
            {
                vertexCount = node.Value.VertexCount;
                return true;
            }
        }
        vertexCount = 0;
        return false;
    }

    private static void AddToMeshCache(MeshKey key, FacetedMesh mesh)
    {
        int vertexCount = 0;
        foreach (var f in mesh.Faces)
            vertexCount += f.Vertices?.Count ?? 0;

        lock (MeshCacheLock)
        {
            if (MeshCache.ContainsKey(key)) return;
            var node = MeshCacheLru.AddFirst(new CachedMesh(key, mesh, vertexCount));
            MeshCache[key] = node;
            _meshCacheVertexTotal += vertexCount;
            EvictMeshCacheOverBudgetLocked();
        }
    }

    private static void EvictMeshCacheOverBudgetLocked()
    {
        // Evicting is always safe: in-flight consumers hold their own reference to the
        // canonical mesh, and consumers only ever receive clones.
        while (_meshCacheVertexTotal > _meshCacheMaxVertices && MeshCacheLru.Count > 0)
        {
            var last = MeshCacheLru.Last!.Value;
            MeshCacheLru.RemoveLast();
            MeshCache.Remove(last.Key);
            _meshCacheVertexTotal -= last.VertexCount;
        }
    }

    /// <summary>
    /// Clones a cached canonical mesh for use by one specific prim. Vertices are copied
    /// because TransformTexCoords rewrites TexCoords in place per prim; everything else
    /// is shared read-only. TextureFace is re-derived from the requesting prim (the
    /// canonical mesh carries the first requester's texture entry).
    /// </summary>
    private static FacetedMesh CloneMeshForPrim(FacetedMesh src, Primitive prim)
    {
        var clone = new FacetedMesh
        {
            Prim     = prim,
            Path     = src.Path,
            Profile  = src.Profile,
            SkinData = src.SkinData,
            Faces    = new List<Face>(src.Faces.Count),
        };
        foreach (var f in src.Faces)
        {
            var cf = f; // struct copy — shares Indices/Weights/TexCoords1
            cf.Vertices = new List<Vertex>(f.Vertices);
            if (prim.Textures != null)
                cf.TextureFace = prim.Textures.GetFace((uint)f.ID);
            clone.Faces.Add(cf);
        }
        return clone;
    }

    /// <summary>
    /// Fetches and decodes a mesh asset, deduplicating concurrent requests for the same
    /// id. The shared task runs on its own 60 s timeout rather than any caller's token —
    /// one caller cancelling (e.g. an object update superseding a build) must not fail
    /// the download for everyone else, and a completed download still lands in the cache
    /// for the follow-up build. Callers bound their own wait with Task.WaitAsync(ct).
    /// </summary>
    private Task<FacetedMesh?> FetchDecodedMeshAsync(Primitive prim, UUID assetId, DetailLevel lod)
    {
        return MeshFetchInflight.GetOrAdd(new MeshKey(assetId, lod), key => new Lazy<Task<FacetedMesh?>>(() => Task.Run(async () =>
        {
            var id = key.AssetId;
            try
            {
                // RequestMeshAsync catches everything internally (including cancellation from
                // this 60s deadline) and returns null rather than throwing, so no separate
                // timeout/cancellation handling is needed here -- see its own try/catch in
                // AssetManager.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                await WaitForMeshCapabilityAsync(timeout.Token).ConfigureAwait(false);
                var meshAsset = await client.Assets.RequestMeshAsync(id, timeout.Token).ConfigureAwait(false);
                if (meshAsset == null)
                {
                    // Debug, not Warning: this is the common shape of a large/multi-MB building
                    // asset timing out or the asset server hiccupping, not evidence of a real
                    // problem on its own -- BuildObjectAsync's per-prim skip (see its own log
                    // line) is what actually signals a visibly broken object.
                    Logger.Log($"PrimMeshBuilder: mesh asset {id} fetch returned null", LogLevel.Debug);
                    return null;
                }

                var mesh = DecodeMesh(prim, meshAsset, key.Lod);
                if (mesh == null && UndecodableMeshes.TryAdd(id, 0))
                    Logger.Log($"PrimMeshBuilder: mesh asset {id} cannot be decoded and will not be requested again", LogLevel.Warning);
                if (mesh != null)
                {
                    // Detach the requesting prim before caching: a cached canonical must
                    // not pin the first requester's Primitive graph (TextureEntry etc.)
                    // for the cache's lifetime — that prim may leave the scene long
                    // before this asset is evicted. Clones stamp their own prim and
                    // re-derive TextureFace, so nothing downstream reads these values.
                    mesh.Prim = new Primitive();
                    for (int i = 0; i < mesh.Faces.Count; i++)
                    {
                        var f = mesh.Faces[i];
                        f.TextureFace = new Primitive.TextureEntryFace(null);
                        mesh.Faces[i] = f;
                    }
                    AddToMeshCache(key, mesh);
                }
                return mesh;
            }
            finally
            {
                // Success: future callers hit the decode cache. Failure: removing the
                // entry lets a later build retry instead of latching the null forever.
                MeshFetchInflight.TryRemove(key, out _);
            }
        }))).Value;
    }

    // Mesh assets never change, so one that fails to decode is not fetched or decoded again.
    private static readonly ConcurrentDictionary<UUID, byte> UndecodableMeshes = new();

    private const int MeshCapabilityWaitMs = 20_000;
    private const int MeshCapabilityPollMs = 250;

    // RequestMeshAsync returns null at once while the region's capabilities are still being
    // fetched, which is the case just after login, a teleport or a region crossing.
    private async Task WaitForMeshCapabilityAsync(CancellationToken ct)
    {
        for (int waited = 0; waited < MeshCapabilityWaitMs; waited += MeshCapabilityPollMs)
        {
            if (client.Network.CurrentSim?.Caps?.GetMeshCapURI() != null) return;
            try { await Task.Delay(MeshCapabilityPollMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// Decodes <paramref name="meshAsset"/> at <paramref name="lod"/>. A level the asset
    /// leaves out or leaves empty is replaced by the next more detailed one that has geometry.
    /// </summary>
    private FacetedMesh? DecodeMesh(Primitive prim, AssetMesh meshAsset, DetailLevel lod)
    {
        for (var level = lod; level < DetailLevel.Highest; level++)
        {
            if (FacetedMesh.TryDecodeFromAsset(prim, meshAsset, level, out var decoded)
                && decoded != null && HasGeometry(decoded))
                return decoded;
        }
        return _mesher.GenerateFacetedMeshMesh(prim, meshAsset.AssetData);
    }

    private static bool HasGeometry(FacetedMesh mesh)
    {
        foreach (var f in mesh.Faces)
            if (f.Vertices is { Count: > 0 } && f.Indices is { Count: > 0 }) return true;
        return false;
    }

    // RenderVolumeLODFactor in the SL viewer; 2.0 is its high-quality default.
    private const float MeshLodFactor = 2f;

    /// <summary>
    /// Level of detail for a mesh prim of size <paramref name="scale"/> seen from
    /// <paramref name="distance"/> metres, following LLVOVolume::calcLOD.
    /// </summary>
    public static DetailLevel MeshLodFor(Vector3 scale, float distance)
    {
        float radius = 0.5f * scale.Length();
        if (radius <= 0f || distance <= 0f) return DetailLevel.Highest;

        float ramp = MeshLodFactor * 2f;
        if (distance < ramp) distance = distance * distance / ramp;
        distance *= MathF.PI / 3f;

        float tan = MeshLodFactor * radius / distance;
        if (tan <= 0.03f) return DetailLevel.Low;
        if (tan <= 0.06f) return DetailLevel.Medium;
        if (tan <= 0.24f) return DetailLevel.High;
        return DetailLevel.Highest;
    }

    /// <summary>
    /// Level of detail for one mesh prim of a linkset. <paramref name="lodViewPosition"/> is
    /// the viewer's position in the linkset's region; null selects full detail.
    /// </summary>
    public static DetailLevel MeshLodFor(Primitive prim, Primitive root, Vector3? lodViewPosition)
    {
        if (lodViewPosition is not { } viewPos) return DetailLevel.Highest;
        var pos = new Vector3(root.Position.X, root.Position.Y, root.Position.Z);
        if (prim.LocalID != root.LocalID)
        {
            var rootRot = new Quaternion(root.Rotation.X, root.Rotation.Y, root.Rotation.Z, root.Rotation.W);
            pos += Vector3.Transform(new Vector3(prim.Position.X, prim.Position.Y, prim.Position.Z), rootRot);
        }
        return MeshLodFor(new Vector3(prim.Scale.X, prim.Scale.Y, prim.Scale.Z), Vector3.Distance(pos, viewPos));
    }

    /// <summary>
    /// Warms the shared asset caches for every unique downloadable asset referenced by
    /// <paramref name="prims"/>, in parallel: mesh assets are downloaded and decoded into
    /// the decoded-mesh cache; sculpt textures get their raw J2K bytes staged into
    /// <see cref="TextureDiskCache"/> (no decode). Run this OUTSIDE the CPU build
    /// scheduler so tessellation slots never sit idle waiting on the network.
    /// Failures are ignored — tessellation falls back to its own download path.
    /// </summary>
    public async Task PrefetchLinksetAssetsAsync(IReadOnlyList<Primitive> prims, CancellationToken ct,
        uint rootLocalId = 0, Vector3? lodViewPosition = null)
    {
        var root = prims.FirstOrDefault(p => p.LocalID == rootLocalId) ?? prims[0];
        List<Task>? fetches = null;
        var seen = new HashSet<UUID>();
        foreach (var prim in prims)
        {
            var sculpt = prim.Sculpt;
            if (sculpt == null || sculpt.SculptTexture == UUID.Zero) continue;
            if (!seen.Add(sculpt.SculptTexture)) continue;

            fetches ??= new List<Task>();
            if (sculpt.Type == SculptType.Mesh)
            {
                var lod = MeshLodFor(prim, root, lodViewPosition);
                if (!UndecodableMeshes.ContainsKey(sculpt.SculptTexture)
                    && !TryGetCachedMesh(sculpt.SculptTexture, lod, out _))
                    fetches.Add(FetchDecodedMeshAsync(prim, sculpt.SculptTexture, lod).WaitAsync(ct));
            }
            else
            {
                fetches.Add(GridTextureHelper.PrefetchJ2KBytesAsync(client, sculpt.SculptTexture, ct));
            }
        }

        if (fetches == null) return;
        try { await Task.WhenAll(fetches).ConfigureAwait(false); }
        catch { /* per-asset failures and cancellation are non-fatal; the build path re-fetches */ }
    }

    private record RawFace(
        float[]       Vertices,
        int           VerticesLength,
        ushort[]      Indices,
        Vector4       Color,
        bool          Fullbright,
        float         Glow,
        bool          HasAlpha,
        UUID          TextureId,
        Matrix4x4     Transform,
        uint          PrimLocalId,
        int           FaceIndex,
        Vector3       Centroid,
        bool          IsTwoSided  = false,
        bool          ForceOpaque = false,
        float         AlphaCutoff = 0.004f,
        float         Shiny       = 0f,
        bool          HasBump     = false,
        FaceAlphaMode AlphaMode   = FaceAlphaMode.None,
        UUID          MaterialId  = default,
        UUID          RenderMaterialId = default,
        bool          IsMirror    = false);

    // ── Public API ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds a <see cref="PrimRenderSubmission"/> from a linkset.
    /// Progress messages are reported via <paramref name="progress"/> on the UI thread.
    /// </summary>
    public async Task<PrimRenderSubmission> BuildAsync(
        IReadOnlyList<Primitive> prims,
        uint                    rootLocalId,
        string                  label,
        IProgress<string>?      progress,
        CancellationToken       ct,
        bool                    isHud                  = false,
        DetailLevel             detailLevel            = DetailLevel.High,
        IProgress<SceneTexturePatch>? texturePatch     = null,
        int                     textureResolutionLevel = -1,
        Action?                 onMeshUnavailable      = null,
        Vector3?                lodViewPosition        = null)
    {
        var (rawFaces, bMin, bMax, flexiPrims, animeshSkins) = await TessellateAsync(prims, rootLocalId, progress, ct, isHud, detailLevel, onMeshUnavailable, lodViewPosition)
                                                                   .ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        var materials = await FetchMaterialsAsync(rawFaces, ct).ConfigureAwait(false);

        var pbrMaterials = await FetchPBRMaterialsAsync(rawFaces, ct).ConfigureAwait(false);

        // Build texture-free faces immediately so the caller can submit geometry
        // and make the object visible without waiting for any downloads.
        var faces = BuildFacesWithoutTextures(rawFaces, materials, pbrMaterials);

        // Mark flexi faces so VkViewportControl.ApplySceneTransformOverrides does NOT
        // stomp their identity Transform with the per-frame root world matrix — their
        // vertex buffers are already produced in world space by FlexiPrimAnimator.
        foreach (var fp in flexiPrims)
        {
            int end = Math.Min(fp.FaceStart + fp.FaceCount, faces.Count);
            for (int fi = fp.FaceStart; fi < end; fi++)
            {
                faces[fi].IsFlexi    = true;
                // Lets the frustum-cull path read this prim's live world bounds
                // (see PrimRenderFace.FlexiOwner) instead of the stale bind-pose AABB.
                faces[fi].FlexiOwner = fp;
            }
        }

        var submission = new PrimRenderSubmission
        {
            Label          = label,
            Faces          = faces.ToArray(),
            BoundsMin      = bMin,
            BoundsMax      = bMax,
            FlexiPrims     = flexiPrims.ToArray(),
            AnimeshSkinData = animeshSkins.Count > 0 ? animeshSkins.ToArray() : [],
        };

        // Stream textures asynchronously in the background — report each patch as it
        // arrives so the caller can forward it to VkViewportControl.PatchSceneObjectTexture.
        int texCount = CountUniqueTextures(rawFaces, materials, pbrMaterials);
        if (texCount > 0)
        {
            progress?.Report($"Loading textures (0 / {texCount})…");
            _ = StreamTexturesAsync(rawFaces, faces, rootLocalId, texCount, progress,
                                    texturePatch, materials, pbrMaterials, ct,
                                    textureResolutionLevel: textureResolutionLevel);
        }

        return submission;
    }

    // ── Tessellation ──────────────────────────────────────────────────────────────

    private async Task<(List<RawFace> faces, Vector3 bMin, Vector3 bMax, List<FlexiPrimInfo> flexiPrims, List<AnimeshFaceSkinData> animeshSkins)> TessellateAsync(
        IReadOnlyList<Primitive> prims,
        uint                    rootLocalId,
        IProgress<string>?      progress,
        CancellationToken       ct,
        bool                    isHud       = false,
        DetailLevel             detailLevel = DetailLevel.High,
        Action?                 onMeshUnavailable = null,
        Vector3?                lodViewPosition = null)
    {
        var faces        = new List<RawFace>();
        var flexiPrims   = new List<FlexiPrimInfo>();
        var animeshSkins = new List<AnimeshFaceSkinData>();
        var bMin         = new Vector3(float.MaxValue);
        var bMax         = new Vector3(float.MinValue);

        var rootPrim = prims.FirstOrDefault(p => p.LocalID == rootLocalId) ?? prims[0];
        var rootRot = new Quaternion(rootPrim.Rotation.X, rootPrim.Rotation.Y, rootPrim.Rotation.Z, rootPrim.Rotation.W);

        for (int pi = 0; pi < prims.Count; pi++)
        {
            ct.ThrowIfCancellationRequested();
            var prim    = prims[pi];
            int primNum = pi + 1;
            progress?.Report($"Building mesh ({primNum} / {prims.Count})…");

            // ── Sculpt / Mesh / Parametric ────────────────────────────────
            var mesh = await GetPrimMeshAsync(prim, ct, detailLevel, MeshLodFor(prim, rootPrim, lodViewPosition)).ConfigureAwait(false);
            if (mesh == null && prim.Sculpt is { Type: SculptType.Mesh } badSculpt
                && UndecodableMeshes.ContainsKey(badSculpt.SculptTexture))
                continue;
            if (mesh == null)
            {
                // Silent before this: a failed mesh fetch/decode (timeout, bad asset, decode
                // exception swallowed elsewhere) just meant this prim contributed zero faces.
                // For a single-prim linkset -- the common shape for large mesh buildings/homes,
                // whose multi-MB assets are the most likely to time out -- that means the WHOLE
                // object silently renders as nothing, with no error anywhere.
                Logger.Log(
                    $"PrimMeshBuilder: mesh unavailable for prim {prim.LocalID} " +
                    $"(sculpt={prim.Sculpt?.SculptTexture}), skipping -- object will be missing faces",
                    LogLevel.Warning);
                onMeshUnavailable?.Invoke();
                continue;
            }

            // ── Build per-prim transform ──────────────────────────────────
            var scale = new Vector3(prim.Scale.X, prim.Scale.Y, prim.Scale.Z);
            // Linden tree/grass mesh generators (GenerateTreeMesh/GenerateGrassMesh) already
            // bake prim.Scale into their vertices' final world-space size (SL's own
            // getScale().magVec()*0.05 formula, since raw species lengths aren't meters) --
            // unlike every other mesh type here, which is built in unit/local space and relies
            // on this transform's CreateScale to reach world size. Applying CreateScale(scale)
            // again on top of already-scaled foliage geometry compounds prim.Scale a second
            // time, inflating trees by another factor of their own Scale (a small tree can come
            // out over 100x too large this way).
            bool isFoliage = prim.PrimData.PCode is PCode.Tree or PCode.NewTree or PCode.Grass;
            var scaleMat = isFoliage ? Matrix4x4.Identity : Matrix4x4.CreateScale(scale);
            Matrix4x4 transform;
            if (prim.LocalID == rootLocalId)
            {
                transform = scaleMat
                          * Matrix4x4.CreateFromQuaternion(rootRot);
            }
            else
            {
                var pos = new Vector3(prim.Position.X, prim.Position.Y, prim.Position.Z);
                var rot = new Quaternion(prim.Rotation.X, prim.Rotation.Y, prim.Rotation.Z, prim.Rotation.W);
                transform = scaleMat
                          * Matrix4x4.CreateFromQuaternion(rot)
                          * Matrix4x4.CreateTranslation(pos)
                          * Matrix4x4.CreateFromQuaternion(rootRot);
            }

            // ── Flexi prim bookkeeping ────────────────────────────────────
            // For flexi prims we capture raw (prim-local, pre-transform) vertex data
            // BEFORE calling AppendFaces so that Z stays in [-0.5, 0.5] — the path
            // parameter the animator needs.  The prim transform is stored in
            // FlexiPrimInfo.AttachTransform and applied by the animator after each
            // deformation tick.
            float[][]? flexiBaseVerts = null;
            if (prim.Flexible != null && prim.PrimData.PathCurve == PathCurve.Flexible)
            {
                int n2 = 0;
                for (int fi = 0; fi < mesh.Faces.Count; fi++)
                    if (mesh.Faces[fi].Vertices.Count > 0) n2++;
                if (n2 > 0)
                {
                    flexiBaseVerts = new float[n2][];
                    int bfi = 0;
                    for (int fi = 0; fi < mesh.Faces.Count; fi++)
                    {
                        var mf = mesh.Faces[fi];
                        if (mf.Vertices.Count == 0) continue;
                        var raw = new float[mf.Vertices.Count * 12];
                        for (int vi = 0; vi < mf.Vertices.Count; vi++)
                        {
                            var v = mf.Vertices[vi];
                            int o = vi * 12;
                            raw[o]     = v.Position.X; raw[o + 1] = v.Position.Y; raw[o + 2] = v.Position.Z;
                            raw[o + 3] = v.Normal.X;   raw[o + 4] = v.Normal.Y;   raw[o + 5] = v.Normal.Z;
                            raw[o + 6] = v.TexCoord.X; raw[o + 7] = v.TexCoord.Y;
                            // tangents 8-11 left as zero; flexi prims rarely use normal maps
                        }
                        flexiBaseVerts[bfi++] = raw;
                    }
                }
            }

            int faceStart = faces.Count;
            // Flexi faces are positioned entirely by the animator via FlexiPrimInfo.AttachTransform;
            // the GPU must NOT apply the rest-pose prim transform on top of the deformed verts.
            AppendFaces(mesh, prim, transform, faces, ref bMin, ref bMax,
                        faceTransformOverride: flexiBaseVerts != null ? Matrix4x4.Identity : (Matrix4x4?)null);

            // Extract bind-space skinning data for standalone rigged mesh prims so that
            // SceneAnimeshStreamer can drive LBS animation each tick.
            if (mesh.SkinData?.JointNames?.Length > 0 && flexiBaseVerts == null)
            {
                var bindShape = RiggedSkinMath.FloatsToMatrix(mesh.SkinData.BindShapeMatrix);
                for (int gi = faceStart; gi < faces.Count; gi++)
                {
                    int fi = faces[gi].FaceIndex;
                    var mf = mesh.Faces[fi];
                    if (mf.Weights == null || mf.Weights.Count == 0) continue;

                    int nv         = mf.Vertices.Count;
                    var bindVerts  = new float[nv * 12];
                    var skinJoints = new int  [nv * 4];
                    var skinWts    = new float[nv * 4];

                    for (int vi = 0; vi < nv; vi++)
                    {
                        var v  = mf.Vertices[vi];
                        var bp = Vector4.Transform(
                            new Vector4(v.Position.X, v.Position.Y, v.Position.Z, 1f), bindShape);
                        var bn = Vector4.Transform(
                            new Vector4(v.Normal.X,   v.Normal.Y,   v.Normal.Z,   0f), bindShape);
                        int o = vi * 12;
                        bindVerts[o    ] = bp.X; bindVerts[o + 1] = bp.Y; bindVerts[o + 2] = bp.Z;
                        bindVerts[o + 3] = bn.X; bindVerts[o + 4] = bn.Y; bindVerts[o + 5] = bn.Z;
                        bindVerts[o + 6] = v.TexCoord.X;
                        bindVerts[o + 7] = v.TexCoord.Y;
                        // tangents 8-11 computed after this loop

                        var vw = vi < mf.Weights.Count ? mf.Weights[vi] : default;
                        int si = vi * 4;
                        skinJoints[si]     = vw.Joint0; skinWts[si]     = vw.Weight0;
                        skinJoints[si + 1] = vw.Joint1; skinWts[si + 1] = vw.Weight1;
                        skinJoints[si + 2] = vw.Joint2; skinWts[si + 2] = vw.Weight2;
                        skinJoints[si + 3] = vw.Joint3; skinWts[si + 3] = vw.Weight3;

                        RiggedSkinMath.NormalizeSkinWeights(mesh.SkinData.JointNames.Length,
                            ref skinJoints[si],     ref skinWts[si],
                            ref skinJoints[si + 1], ref skinWts[si + 1],
                            ref skinJoints[si + 2], ref skinWts[si + 2],
                            ref skinJoints[si + 3], ref skinWts[si + 3]);
                    }

                    var faceIndices = mf.Indices.Select(idx => (ushort)idx).ToArray();
                    ComputeTangents(bindVerts, nv, faceIndices);

                    animeshSkins.Add(new AnimeshFaceSkinData
                    {
                        FaceIndex = gi,
                        BindVerts = bindVerts,
                        SkinData  = mesh.SkinData,
                        Joints    = skinJoints,
                        Weights   = skinWts,
                    });
                }
            }

            if (flexiBaseVerts != null)
            {
                int faceCount = faces.Count - faceStart;
                if (faceCount > 0 && faceCount == flexiBaseVerts.Length)
                {
                    int segments = FlexiPrimAnimator.ComputeSegmentCount(prim.Flexible!.Softness);
                    int profileVerts = mesh.Faces.Count > 0 && mesh.Faces[0].Vertices.Count > 0
                        ? mesh.Faces[0].Vertices.Count / Math.Max(1, segments)
                        : 4;

                    flexiPrims.Add(new FlexiPrimInfo
                    {
                        Prim               = prim,
                        FaceStart          = faceStart,
                        FaceCount          = faceCount,
                        BaseVertices       = flexiBaseVerts,
                        PathSegments       = segments,
                        ProfileVertexCount = profileVerts,
                        Scale              = prim.Scale,
                        AttachTransform    = transform,
                    });
                }
            }
        }

        if (faces.Count == 0 || bMin.X == float.MaxValue)
        {
            bMin = new Vector3(-0.5f);
            bMax = new Vector3( 0.5f);
        }

        return (faces, bMin, bMax, flexiPrims, animeshSkins);
    }

    private async Task<FacetedMesh?> DownloadMeshAsync(Primitive prim, CancellationToken ct, DetailLevel lod)
    {
        var meshId = prim.Sculpt!.SculptTexture;
        if (UndecodableMeshes.ContainsKey(meshId)) return null;

        if (!TryGetCachedMesh(meshId, lod, out var canonical))
            canonical = (await FetchDecodedMeshAsync(prim, meshId, lod).WaitAsync(ct).ConfigureAwait(false))!;
        if (canonical == null) return null;

        // A rigged mesh is sized by its skeleton, not by the prim's scale, so the level
        // chosen from the prim's size does not apply to it.
        if (lod != DetailLevel.Highest && canonical.SkinData != null)
            return await DownloadMeshAsync(prim, ct, DetailLevel.Highest).ConfigureAwait(false);

        // Clone even for the first caller: concurrent awaiters of the same in-flight
        // fetch all receive the same canonical instance, and face packing mutates it.
        return CloneMeshForPrim(canonical, prim);
    }

    // ── Texture fetching ──────────────────────────────────────────────────────────

    private static int CountUniqueTextures(
        List<RawFace> faces,
        Dictionary<UUID, LegacyMaterial>? materials = null,
        Dictionary<UUID, AssetMaterial>? pbrMaterials = null)
    {
        var ids = new HashSet<UUID>();
        foreach (var f in faces)
        {
            if (f.TextureId != UUID.Zero) ids.Add(f.TextureId);

            // PBR textures take priority over legacy when present.
            if (pbrMaterials != null && f.RenderMaterialId != UUID.Zero
                && pbrMaterials.TryGetValue(f.RenderMaterialId, out var pbr))
            {
                for (int i = 0; i < AssetMaterial.TEXTURE_COUNT; i++)
                {
                    if (pbr.TextureIds[i] != UUID.Zero)
                        ids.Add(pbr.TextureIds[i]);
                }
            }
            else if (materials != null && f.MaterialId != UUID.Zero
                && materials.TryGetValue(f.MaterialId, out var mat))
            {
                if (mat.NormalMap != UUID.Zero)   ids.Add(mat.NormalMap);
                if (mat.SpecularMap != UUID.Zero)  ids.Add(mat.SpecularMap);
            }
        }
        return ids.Count;
    }

    /// <summary>
    /// Constructs a <see cref="PrimRenderFace"/> list with all material / alpha state
    /// resolved but <em>no</em> texture bitmaps attached (all texture fields are null).
    /// Texture delivery is deferred to <see cref="StreamTexturesAsync"/>.
    /// </summary>
    private static List<PrimRenderFace> BuildFacesWithoutTextures(
        List<RawFace>                     rawFaces,
        Dictionary<UUID, LegacyMaterial>? materials,
        Dictionary<UUID, AssetMaterial>?  pbrMaterials)
    {
        var result = new List<PrimRenderFace>(rawFaces.Count);
        foreach (var rf in rawFaces)
        {
            // Resolve PBR material if present.
            AssetMaterial? pbr  = null;
            bool isPBR = pbrMaterials != null && rf.RenderMaterialId != UUID.Zero
                      && pbrMaterials.TryGetValue(rf.RenderMaterialId, out pbr);

            LegacyMaterial? mat  = null;
            bool hasMaterial = !isPBR && materials != null && rf.MaterialId != UUID.Zero
                             && materials.TryGetValue(rf.MaterialId, out mat);

            if (isPBR && pbr != null)
            {
                // PBR alpha mode
                FaceAlphaMode alphaMode;
                bool hasAlpha;
                if (rf.ForceOpaque)
                {
                    hasAlpha  = false;
                    alphaMode = FaceAlphaMode.None;
                }
                else
                {
                    alphaMode = pbr.AlphaMode switch
                    {
                        GltfAlphaMode.Blend => FaceAlphaMode.Blend,
                        GltfAlphaMode.Mask  => FaceAlphaMode.Mask,
                        _                   => FaceAlphaMode.None,
                    };
                    hasAlpha = alphaMode == FaceAlphaMode.Blend;
                }

                float alphaCutoff = alphaMode == FaceAlphaMode.Mask ? pbr.AlphaCutoff : 0.004f;

                var bcf = pbr.BaseColorFactor;
                var baseColorFactor = new Vector4(
                    bcf.R * rf.Color.X, bcf.G * rf.Color.Y,
                    bcf.B * rf.Color.Z, bcf.A * rf.Color.W);

                static UvTransform ToUvXform(GltfTextureTransform t) =>
                    new(t.Offset.X, t.Offset.Y, t.Scale.X, t.Scale.Y, t.Rotation);

                result.Add(new PrimRenderFace
                {
                    Vertices                 = rf.Vertices,
                    VerticesLength           = rf.VerticesLength,
                    Indices                  = rf.Indices,
                    Color                    = rf.Color,
                    Fullbright               = rf.Fullbright,
                    Glow                     = rf.Glow,
                    HasAlpha                 = hasAlpha,
                    AlphaMode                = alphaMode,
                    AlphaCutoff              = alphaCutoff,
                    Transform                = rf.Transform,
                    PrimLocalId              = rf.PrimLocalId,
                    FaceIndex                = rf.FaceIndex,
                    Centroid                 = rf.Centroid,
                    IsTwoSided               = pbr.DoubleSided || rf.IsTwoSided,
                    IsPBR                    = true,
                    BaseColorFactor          = baseColorFactor,
                    MetallicFactor           = pbr.MetallicFactor,
                    RoughnessFactor          = pbr.RoughnessFactor,
                    EmissiveFactor           = new Vector3(
                        pbr.EmissiveFactor.X, pbr.EmissiveFactor.Y, pbr.EmissiveFactor.Z),
                    BaseColorUvXform         = ToUvXform(pbr.TextureTransforms[AssetMaterial.TEXTURE_BASE_COLOR]),
                    PbrNormalUvXform         = ToUvXform(pbr.TextureTransforms[AssetMaterial.TEXTURE_NORMAL]),
                    MetallicRoughnessUvXform = ToUvXform(pbr.TextureTransforms[AssetMaterial.TEXTURE_METALLIC_ROUGHNESS]),
                    EmissiveUvXform          = ToUvXform(pbr.TextureTransforms[AssetMaterial.TEXTURE_EMISSIVE]),
                    IsMirror                 = rf.IsMirror,
                });
            }
            else
            {
                // Legacy path — alpha mode without knowledge of texture alpha yet.
                FaceAlphaMode legacyAlphaMode;
                bool legacyHasAlpha;
                // True only when the alpha mode came from the face colour alone (no explicit
                // material/force-opaque override). Such faces are eligible to be upgraded to
                // the alpha pass once their albedo texture is decoded and found to be transparent.
                bool legacyAlphaAuto = false;
                if (rf.ForceOpaque)
                {
                    legacyHasAlpha  = false;
                    legacyAlphaMode = FaceAlphaMode.None;
                }
                else if (mat != null && mat.DiffuseAlphaMode != LegacyMaterialAlphaMode.Default)
                {
                    legacyAlphaMode = (FaceAlphaMode)(byte)mat.DiffuseAlphaMode;
                    legacyHasAlpha  = legacyAlphaMode == FaceAlphaMode.Blend;
                }
                else
                {
                    legacyAlphaMode = rf.AlphaMode;
                    legacyHasAlpha  = legacyAlphaMode == FaceAlphaMode.Blend;
                    legacyAlphaAuto = true;
                }

                float legacyAlphaCutoff = rf.AlphaCutoff;
                if (mat != null && legacyAlphaMode == FaceAlphaMode.Mask)
                    legacyAlphaCutoff = mat.AlphaMaskCutoff / 255f;

                var normalUv  = UvTransform.Default;
                var specUv    = UvTransform.Default;
                var specColor = Vector4.One;
                float specExp = 0f;
                float envInt  = 0f;
                if (mat != null)
                {
                    normalUv = new UvTransform(
                        (float)mat.NormalMapOffsetX, (float)mat.NormalMapOffsetY,
                        (float)mat.NormalMapRepeatX, (float)mat.NormalMapRepeatY,
                        (float)mat.NormalMapRotation);
                    specUv = new UvTransform(
                        (float)mat.SpecularMapOffsetX, (float)mat.SpecularMapOffsetY,
                        (float)mat.SpecularMapRepeatX, (float)mat.SpecularMapRepeatY,
                        (float)mat.SpecularMapRotation);
                    specColor = new Vector4(
                        mat.SpecularColor.R, mat.SpecularColor.G,
                        mat.SpecularColor.B, mat.SpecularColor.A);
                    specExp = mat.SpecularExponent / 255f;
                    envInt  = mat.EnvironmentIntensity / 255f;
                }

                result.Add(new PrimRenderFace
                {
                    Vertices             = rf.Vertices,
                    VerticesLength       = rf.VerticesLength,
                    Indices              = rf.Indices,
                    Color                = rf.Color,
                    Fullbright           = rf.Fullbright,
                    Glow                 = rf.Glow,
                    HasAlpha             = legacyHasAlpha,
                    AlphaMode            = legacyAlphaMode,
                    AlphaAuto            = legacyAlphaAuto,
                    Shiny                = rf.Shiny,
                    HasBump              = rf.HasBump,
                    Transform            = rf.Transform,
                    PrimLocalId          = rf.PrimLocalId,
                    FaceIndex            = rf.FaceIndex,
                    Centroid             = rf.Centroid,
                    IsTwoSided           = rf.IsTwoSided,
                    AlphaCutoff          = legacyAlphaCutoff,
                    HasMaterial          = hasMaterial && mat != null,
                    SpecularColor        = specColor,
                    SpecularExponent     = specExp,
                    EnvironmentIntensity = envInt,
                    NormalUvXform        = normalUv,
                    SpecularUvXform      = specUv,
                    IsMirror             = rf.IsMirror,
                });
            }
        }
        return result;
    }

    /// <summary>
    /// Downloads each unique texture for the linkset and reports a
    /// <see cref="SceneTexturePatch"/> per face/slot as each bitmap arrives.
    /// This runs in the background after the geometry submission has already been
    /// forwarded to the viewport; the viewport applies each patch on the next frame.
    /// </summary>
    // Higher asset-pipeline priority for attachment textures so they arrive before
    // distant scene-object textures.  Matches the SL viewer's boost for worn content.
    private const float AttachmentTexturePriority = 200000f;

    // Global cap on concurrent texture downloads across ALL PrimMeshBuilder instances.
    // Each gate slot spans: network I/O → J2K decode → Preprocess (flip/convert) →
    // spin-wait inside PatchSceneObjectTexture until the GL queue drains below 2 000.
    // 8 slots keeps the network pipeline full while bounding peak in-flight bitmap RAM
    // to ~8 × 4 MB (worst-case 4K RGBA) = ~32 MB.
    private static readonly SemaphoreSlim GlobalTextureGate = new(8, 8);

    private async Task StreamTexturesAsync(
        List<RawFace>                     rawFaces,
        List<PrimRenderFace>              faces,
        uint                              rootLocalId,
        int                               total,
        IProgress<string>?                progress,
        IProgress<SceneTexturePatch>?     texturePatch,
        Dictionary<UUID, LegacyMaterial>? materials,
        Dictionary<UUID, AssetMaterial>?  pbrMaterials,
        CancellationToken                 ct,
        float                             texturePriority        = 101300f,
        int                               textureResolutionLevel = -1)
    {
        // Build a map from UUID → list of (primLocalId, faceIndex, slot) so a single
        // download satisfies every face that shares the same texture.
        // Each entry carries the prim's own LocalID because child prims in a linkset
        // have PrimLocalId != rootLocalId; the viewport matches by PrimLocalId + FaceIndex.
        var slotMap = new Dictionary<UUID, List<(uint PrimLocalId, int FaceIndex, TextureSlot Slot)>>();

        for (int fi = 0; fi < rawFaces.Count; fi++)
        {
            var rf = rawFaces[fi];

            void Register(UUID id, TextureSlot slot)
            {
                if (id == UUID.Zero) return;
                if (!slotMap.TryGetValue(id, out var list))
                    slotMap[id] = list = new List<(uint, int, TextureSlot)>();
                list.Add((rf.PrimLocalId, rf.FaceIndex, slot));
            }

            if (pbrMaterials != null && rf.RenderMaterialId != UUID.Zero
                && pbrMaterials.TryGetValue(rf.RenderMaterialId, out var pbr))
            {
                Register(pbr.TextureIds[AssetMaterial.TEXTURE_BASE_COLOR], TextureSlot.Albedo);
                Register(pbr.TextureIds[AssetMaterial.TEXTURE_NORMAL],     TextureSlot.Normal);
                Register(pbr.TextureIds[AssetMaterial.TEXTURE_METALLIC_ROUGHNESS], TextureSlot.MetallicRoughness);
                Register(pbr.TextureIds[AssetMaterial.TEXTURE_EMISSIVE],   TextureSlot.Emissive);
                // Albedo fallback to diffuse TE texture when PBR base-color slot is empty.
                if (pbr.TextureIds[AssetMaterial.TEXTURE_BASE_COLOR] == UUID.Zero)
                    Register(rf.TextureId, TextureSlot.Albedo);
            }
            else
            {
                Register(rf.TextureId, TextureSlot.Albedo);
                if (materials != null && rf.MaterialId != UUID.Zero
                    && materials.TryGetValue(rf.MaterialId, out var mat))
                {
                    Register(mat.NormalMap,   TextureSlot.Normal);
                    Register(mat.SpecularMap, TextureSlot.Specular);
                }
            }
        }

        int loaded = 0;

        var tasks = slotMap.Select(kvp => Task.Run(async () =>
        {
            // Acquire the global gate — this bounds total in-flight bitmaps across
            // all linksets so we never hold thousands of decoded SKBitmaps in RAM
            // while the GL thread drains the upload queue at 5 objects/frame.
            await GlobalTextureGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var id    = kvp.Key;
                var slots = kvp.Value;

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var linked  = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

                // Progressive decode callback: report a fast low-res preview before the full
                // bitmap arrives.  Only sent for full-quality builds (textureResolutionLevel == -1)
                // because the final result for LOD builds is already low-res — a preview-of-a-preview
                // adds no visible benefit and doubles the patch traffic.
                IProgress<SKBitmap>? progressiveDecode = (texturePatch != null && slots.Count > 0
                                                          && textureResolutionLevel == -1)
                    ? new Progress<SKBitmap>(partial =>
                    {
                        var (primLocalId, faceIndex, slot) = slots[0];
                        var copy = partial.Copy(partial.ColorType);
                        partial.Dispose(); // Copy() is synchronous; dispose source to prevent native memory leak
                        if (copy != null)
                            texturePatch.Report(new SceneTexturePatch(primLocalId, faceIndex, slot, copy));
                    })
                    : null;

                var bmp = await GridTextureHelper.DownloadSkBitmapAsync(
                              client, id, progress: progressiveDecode, ct: linked.Token,
                              priority: texturePriority, resolutionLevel: textureResolutionLevel)
                                                  .ConfigureAwait(false);

                int n = Interlocked.Increment(ref loaded);
                progress?.Report($"Loading textures ({n} / {total})…");

                if (bmp == null) return;

                // Decide once, here on the background thread, whether this texture is actually
                // transparent — but only if some face uses it as its albedo. The viewport uses
                // this to move opaque-tinted legacy faces with a transparent texture into the
                // alpha pass (without it they render fully opaque). Scanning here keeps the
                // per-pixel work off the GL render thread.
                bool texHasAlpha = false;
                for (int si = 0; si < slots.Count; si++)
                    if (slots[si].Slot == TextureSlot.Albedo) { texHasAlpha = BitmapHasTransparency(bmp); break; }

                // Final (full-quality) bitmap: report one patch per face/slot that uses it.
                // Ownership of `bmp` transfers to the last Report call.  If Report throws
                // (e.g. OCE from PatchSceneObjectTexture) before we reach the last slot,
                // `bmp` would leak; wrapping in try/finally ensures disposal on any exit.
                if (texturePatch != null)
                {
                    var compressed = textureResolutionLevel == -1 && VkApi.IsInitialized && VkApi.Context.SupportsBc3
                        ? TextureDiskCache.TryGetCompressedPixels(id)
                        : null;
                    bool bmpOwned = true; // we still own bmp until the last Report succeeds
                    try
                    {
                        for (int si = 0; si < slots.Count; si++)
                        {
                            var (primLocalId, faceIndex, slot) = slots[si];
                            // Last slot takes the original bitmap; earlier ones get a copy.
                            var delivery = (si < slots.Count - 1) ? bmp.Copy(bmp.ColorType) : bmp;
                            if (delivery != null)
                            {
                                if (si == slots.Count - 1) bmpOwned = false; // transfer ownership
                                texturePatch.Report(new SceneTexturePatch(primLocalId, faceIndex, slot, delivery)
                                {
                                    TextureHasAlpha    = texHasAlpha,
                                    ResolutionLevel    = textureResolutionLevel,
                                    TextureId          = id,
                                    CompressedPixels   = compressed,
                                });
                            }
                        }
                    }
                    finally
                    {
                        if (bmpOwned) bmp.Dispose();
                    }
                }
                else
                {
                    bmp.Dispose();
                }
            }
            finally
            {
                GlobalTextureGate.Release();
            }
        }, ct)).ToList();

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Returns true if <paramref name="bmp"/> has a meaningfully non-opaque alpha channel.
    /// Alpha occupies byte 3 of every pixel in both RGBA8888 and BGRA8888 — the only 32-bit
    /// layouts CoreJ2K emits — so a single strided scan works for either. A threshold below
    /// 255 ignores the stray near-opaque pixels that JPEG2000 ringing can leave on otherwise
    /// solid textures, which would otherwise push opaque faces into the alpha pass needlessly.
    /// </summary>
    private static bool BitmapHasTransparency(SKBitmap bmp)
    {
        // 2-component J2K → SKColorType.Rg88: R = luminance, G = alpha.
        // Skia forces AlphaType = Opaque for no-alpha color types, so the normal
        // early-out below fires even though the G channel carries real alpha data.
        if (bmp.ColorType == SKColorType.Rg88)
        {
            var px = bmp.GetPixelSpan();
            for (int i = 1; i < px.Length; i += 2) // G byte = alpha
                if (px[i] < 250) return true;
            return false;
        }

        // An opaque alpha type cannot carry transparency — cheap early-out, no scan.
        if (bmp.AlphaType == SKAlphaType.Opaque) return false;
        if (bmp.BytesPerPixel != 4) return false; // unexpected layout: be conservative (treat as opaque)

        var pixels = bmp.GetPixelSpan();
        for (int i = 3; i < pixels.Length; i += 4)
            if (pixels[i] < 250) return true;
        return false;
    }

    // ── Material fetching ────────────────────────────────────────────────────────

    private async Task<Dictionary<UUID, LegacyMaterial>?> FetchMaterialsAsync(
        List<RawFace>     rawFaces,
        CancellationToken ct)
    {
        var needed = new HashSet<UUID>();
        foreach (var rf in rawFaces)
        {
            if (rf.MaterialId == UUID.Zero) continue;
            lock (_materialCacheLock)
            {
                if (_materialCache.ContainsKey(rf.MaterialId)) continue;
            }
            needed.Add(rf.MaterialId);
        }

        if (needed.Count == 0)
        {
            // Return cached results if any faces reference materials already cached.
            lock (_materialCacheLock)
            {
                if (_materialCache.Count == 0) return null;
                var cached = new Dictionary<UUID, LegacyMaterial>();
                foreach (var rf in rawFaces)
                {
                    if (rf.MaterialId != UUID.Zero
                        && _materialCache.TryGetValue(rf.MaterialId, out var m) && m != null
                        && !cached.ContainsKey(rf.MaterialId))
                        cached[rf.MaterialId] = m;
                }
                return cached.Count > 0 ? cached : null;
            }
        }

        var sim = client.Network.CurrentSim;
        if (sim == null) return null;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var linked  = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var fetched = await client.Objects.RequestMaterialsAsync(sim, needed, linked.Token)
                                              .ConfigureAwait(false);

            var byId = new Dictionary<UUID, LegacyMaterial>();
            foreach (var mat in fetched)
                byId[mat.ID] = mat;

            lock (_materialCacheLock)
            {
                // Same pattern as PBR cache: never overwrite a successful fetch with null.
                // Two concurrent builds fetching the same material UUID could otherwise
                // have the failed fetch poison the cache entry written by the successful one.
                foreach (var id in needed)
                {
                    if (byId.TryGetValue(id, out var m))
                        _materialCache.AddOrUpdate(id, m);
                    else if (!_materialCache.ContainsKey(id))
                        _materialCache.AddOrUpdate(id, null);
                }
            }
        }
        catch
        {
            lock (_materialCacheLock)
            {
                foreach (var id in needed)
                    if (!_materialCache.ContainsKey(id))
                        _materialCache.AddOrUpdate(id, null);
            }
        }

        // Build the final result dict from cache for all faces in this build.
        lock (_materialCacheLock)
        {
            var result = new Dictionary<UUID, LegacyMaterial>();
            foreach (var rf in rawFaces)
            {
                if (rf.MaterialId != UUID.Zero
                    && _materialCache.TryGetValue(rf.MaterialId, out var m) && m != null
                    && !result.ContainsKey(rf.MaterialId))
                    result[rf.MaterialId] = m;
            }
            return result.Count > 0 ? result : null;
        }
    }

    // ── Shared prim helpers ───────────────────────────────────────────────────────

    /// <summary>Fetches GLTF PBR render materials for faces that have a RenderMaterialID.</summary>
    private async Task<Dictionary<UUID, AssetMaterial>?> FetchPBRMaterialsAsync(
        List<RawFace>     rawFaces,
        CancellationToken ct)
    {
        var needed = new HashSet<UUID>();
        foreach (var rf in rawFaces)
        {
            if (rf.RenderMaterialId == UUID.Zero) continue;
            lock (_pbrCacheLock)
            {
                if (_pbrCache.ContainsKey(rf.RenderMaterialId)) continue;
            }
            needed.Add(rf.RenderMaterialId);
        }

        if (needed.Count > 0)
        {
            var tasks = needed.Select(id => Task.Run(async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var linked  = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

                var result = await client.Assets.RequestAssetAsync(id, AssetType.Material, true, linked.Token)
                    .ConfigureAwait(false) as AssetMaterial;
                result?.Decode();
                lock (_pbrCacheLock)
                {
                    // Never overwrite a successful fetch with a failure: two concurrent
                    // builds for different objects may both need the same material UUID.
                    // If one fetch times out after the other succeeds, the null result
                    // must not poison the cache entry and block future PBR texture loads.
                    if (result != null)
                        _pbrCache.AddOrUpdate(id, result);
                    else if (!_pbrCache.ContainsKey(id))
                        _pbrCache.AddOrUpdate(id, null);
                }
            }, ct)).ToList();

            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch
            {
                lock (_pbrCacheLock)
                {
                    foreach (var id in needed)
                        if (!_pbrCache.ContainsKey(id))
                            _pbrCache.AddOrUpdate(id, null);
                }
            }
        }

        // Build result dict from cache.
        lock (_pbrCacheLock)
        {
            var result = new Dictionary<UUID, AssetMaterial>();
            foreach (var rf in rawFaces)
            {
                if (rf.RenderMaterialId != UUID.Zero
                    && _pbrCache.TryGetValue(rf.RenderMaterialId, out var m) && m != null
                    && !result.ContainsKey(rf.RenderMaterialId))
                    result[rf.RenderMaterialId] = m;
            }
            return result.Count > 0 ? result : null;
        }
    }

    // ── Linden tree / grass procedural geometry ──────────────────────────────────
    //
    // Recursion structure verified against the actual SL viewer source
    // (indra/newview/llvotree.cpp genBranchPipeline/calcNumVerts, llvograss.cpp
    // plantBlades/getGeometry) rather than reconstructed from general knowledge:
    // every segment (trunk *or* branch) recurses into `Branches` children (depth-1)
    // AND, if it still has TrunkDepth budget left, ALSO continues the trunk itself
    // (same depth, trunk_depth-1, rotated only by a fixed 70.5 degree Z "phase" spiral,
    // no droop) -- so branches sprout in whorls off every trunk segment, not just off
    // a single straight pre-built trunk. Leaf UV rect (0.52,0.52)-(0.98,1.0) and bark
    // UV U-range [0,0.5] are the real species-texture layout (LEAF_LEFT/RIGHT/TOP/BOTTOM
    // constants in llvotree.cpp), not a guess. Branch/trunk geometry itself is still a
    // flat double-sided crossed quad rather than SL's revolved cylinder -- an approved
    // simplification (see this session's plan file) that keeps the recursive branching
    // *structure* and species texture correct without a full LOD-cylinder mesher.
    //
    // Every branch/leaf quad is emitted TWICE (normal + reverse winding, flipped normal)
    // rather than relying on PrimRenderFace.IsTwoSided (present but not confirmed wired to
    // an actual GPU cull-mode toggle -- VkPrimPipeline.cs hardcodes CullMode.BackBit).
    // Cheap for these low-poly elements, and correct regardless of what IsTwoSided does.
    //
    // ushort indices cap a single Face at 65535 vertices. Because branches now sprout at
    // every trunk segment (not just after one straight trunk), pathological species
    // parameters can generate far more geometry than a naive Branches^Depth estimate --
    // GenerateBranch hard-stops (falls back to a leaf) once the vertex count nears the
    // ushort ceiling, so index overflow can't happen regardless of species data.

    private const float DegToRad = MathF.PI / 180f;
    private const int MaxTreeVertices = 60_000; // guards the 65535 ushort index ceiling

    // Leaf UV sub-rect within the shared species texture (LEAF_LEFT/RIGHT/TOP/BOTTOM in
    // llvotree.cpp) -- bark occupies the other ~half of the texture (U in [0, 0.5]).
    private const float LeafUvLeft = 0.52f;
    private const float LeafUvRight = 0.98f;
    private const float LeafUvBottom = 0.52f;
    private const float LeafUvTop = 1.0f;

    // Grass species' BladeSizeX/Y are multipliers on these fixed base dimensions
    // (GRASS_BLADE_BASE/GRASS_BLADE_HEIGHT in llvograss.cpp), not absolute meters.
    private const float GrassBladeBaseWidth = 0.25f;
    private const float GrassBladeBaseHeight = 0.5f;

    /// <summary>Builds a single-<see cref="Face"/> <see cref="FacetedMesh"/> for a Linden
    /// tree prim (<see cref="PCode.Tree"/>/<see cref="PCode.NewTree"/>) via the recursive
    /// trunk/branch/leaf structure in <see cref="GenerateBranch"/>. Deterministic per prim
    /// (seeded from <see cref="Primitive.ID"/>) so rebuilding the same tree (LOD change,
    /// texture patch, etc.) never changes its shape.</summary>
    private FacetedMesh GenerateTreeMesh(Primitive prim)
    {
        var def = prim.GetTreeDefinition();
        var rng = new Random(prim.ID.GetHashCode());
        var vertices = new List<Vertex>();
        var indices = new List<ushort>();

        // Species lengths (e.g. TrunkLength up to ~11) are raw XML units, not meters --
        // llvotree.cpp's updateMesh() maps them into the prim's actual world size via
        // getScale().magVec() * 0.05. Without this the tree renders ~magVec()*20x too big.
        float scaleMag = MathF.Sqrt(prim.Scale.X * prim.Scale.X + prim.Scale.Y * prim.Scale.Y
            + prim.Scale.Z * prim.Scale.Z);
        float sizeFactor = Math.Max(0.001f, scaleMag * 0.05f);

        int trunkDepth = Math.Max(0, (int)MathF.Round(def.TrunkDepth));
        int depth = Math.Max(0, def.Depth);
        GenerateBranch(vertices, indices, rng, in def, Vector3.Zero, Quaternion.Identity,
            depth, trunkDepth, scale: 1f, sizeFactor);

        return BuildSingleFaceTreeMesh(prim, vertices, indices);
    }

    /// <summary>Recursive trunk/branch step, matching llvotree.cpp's genBranchPipeline:
    /// emits one bark segment along <paramref name="orient"/>'s local +Z, then (while
    /// <paramref name="depth"/> remains) always splits into <see cref="TreeDefinition.Branches"/>
    /// child branches (depth-1, droop/twist rotated, no further trunk continuation) and,
    /// if <paramref name="trunkDepth"/> is still &gt;0, additionally continues the trunk
    /// itself (same depth, trunkDepth-1, straight -- only a 70.5 degree phase spiral so the
    /// next whorl of branches lands at a different angle). At depth 0, emits a leaf cross
    /// instead of a segment.</summary>
    private void GenerateBranch(List<Vertex> vertices, List<ushort> indices, Random rng,
        in TreeDefinition def, Vector3 pos, Quaternion orient, int depth, int trunkDepth, float scale,
        float sizeFactor)
    {
        if (vertices.Count >= MaxTreeVertices)
            return; // hard stop: guards the ushort index ceiling on pathological species data

        if (depth <= 0)
        {
            Vector3 leafUp = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, orient));
            Vector3 leafRight = Vector3.Normalize(Vector3.Transform(Vector3.UnitX, orient));
            float leafSize = Math.Max(0.02f, scale * def.LeafScale * sizeFactor);
            float jitterDeg = ((float)rng.NextDouble() * 2f - 1f) * def.LeafRotate;
            EmitLeafCross(vertices, indices, pos, leafUp, leafRight, leafSize, leafSize, jitterDeg);
            return;
        }

        bool useTrunkSizing = trunkDepth > 0 || scale == 1f;
        float length = scale * (useTrunkSizing ? def.TrunkLength : def.BranchLength) * sizeFactor;
        float aspect = useTrunkSizing ? def.TrunkAspect : def.BranchAspect;
        float width = Math.Max(0.001f, length * aspect);

        Vector3 dir = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, orient));
        Vector3 endPos = pos + dir * length;
        EmitBranchSegment(vertices, indices, pos, endPos, width, width * def.Taper, def.RepeatZ);

        int numBranches = Math.Max(1, (int)MathF.Round(def.Branches));
        float constantTwist = 360f / numBranches;
        float childScale = scale * def.ScaleStep;

        for (int i = 0; i < numBranches && vertices.Count < MaxTreeVertices; i++)
        {
            float twistAngle = constantTwist * i + ((i % 2 == 0) ? def.Twist : -def.Twist) * i;
            Quaternion localDelta =
                Quaternion.CreateFromAxisAngle(Vector3.UnitZ, twistAngle * DegToRad) *
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, def.Droop * DegToRad);
            Quaternion childOrient = orient * localDelta;

            GenerateBranch(vertices, indices, rng, in def, endPos, childOrient,
                depth - 1, 0, childScale, sizeFactor);
        }

        if (trunkDepth > 0 && vertices.Count < MaxTreeVertices)
        {
            Quaternion trunkDelta = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 70.5f * DegToRad);
            Quaternion trunkOrient = orient * trunkDelta;

            GenerateBranch(vertices, indices, rng, in def, endPos, trunkOrient,
                depth, trunkDepth - 1, childScale, sizeFactor);
        }
    }

    /// <summary>Any unit vector perpendicular to <paramref name="dir"/> -- used to lay out
    /// a bark segment's two crossed quads. Falls back to a different reference axis when
    /// <paramref name="dir"/> is (near-)parallel to world-up, avoiding a degenerate
    /// near-zero-length cross product.</summary>
    private static Vector3 ComputePerpendicular(Vector3 dir)
    {
        Vector3 perp = Vector3.Cross(dir, Vector3.UnitZ);
        if (perp.LengthSquared() < 1e-6f) perp = Vector3.Cross(dir, Vector3.UnitX);
        return Vector3.Normalize(perp);
    }

    /// <summary>Emits one bark segment as two perpendicular double-sided quads (a "cross"),
    /// from <paramref name="pos"/> to <paramref name="endPos"/>, width tapering
    /// <paramref name="baseRadius"/> -&gt; <paramref name="tipRadius"/>. Bark UV: U spans
    /// [0, 0.5] (the bark half of the shared species texture -- see the section header;
    /// the leaf half is [0.52, 0.98]x[0.52, 1.0]), V spans 0..<paramref name="repeatZ"/>
    /// (tiled along the segment's length, matching <see cref="TreeDefinition.RepeatZ"/>).</summary>
    private static void EmitBranchSegment(List<Vertex> vertices, List<ushort> indices,
        Vector3 pos, Vector3 endPos, float baseRadius, float tipRadius, int repeatZ)
    {
        Vector3 dir = endPos - pos;
        if (dir.LengthSquared() < 1e-10f) return;
        dir = Vector3.Normalize(dir);
        Vector3 right1 = ComputePerpendicular(dir);
        Vector3 right2 = Vector3.Normalize(Vector3.Cross(dir, right1));
        float v1 = Math.Max(1, repeatZ);

        EmitDoubleSidedQuad(vertices, indices,
            pos - right1 * baseRadius, pos + right1 * baseRadius,
            endPos + right1 * tipRadius, endPos - right1 * tipRadius,
            new Vector2(0, 0), new Vector2(0.5f, 0), new Vector2(0.5f, v1), new Vector2(0, v1),
            right2);
        EmitDoubleSidedQuad(vertices, indices,
            pos - right2 * baseRadius, pos + right2 * baseRadius,
            endPos + right2 * tipRadius, endPos - right2 * tipRadius,
            new Vector2(0, 0), new Vector2(0.5f, 0), new Vector2(0.5f, v1), new Vector2(0, v1),
            right1);
    }

    /// <summary>Emits a 2-quad leaf/blade billboard cross centered at <paramref name="center"/>,
    /// extending along <paramref name="up"/> from its base, <paramref name="width"/> wide and
    /// <paramref name="height"/> tall, with the second quad's reference edge rotated
    /// <paramref name="rotationDeg"/> + 90 degrees around <paramref name="up"/> from
    /// <paramref name="refRight"/> (tree callers pass the branch tip's own tilted local frame so
    /// leaves fan out with the branch instead of always billboarding to world-up; grass passes
    /// world Z/X). UV uses the real species-texture leaf sub-rect (see the section header).</summary>
    private static void EmitLeafCross(List<Vertex> vertices, List<ushort> indices,
        Vector3 center, Vector3 up, Vector3 refRight, float width, float height, float rotationDeg)
    {
        up = Vector3.Normalize(up);
        refRight = Vector3.Normalize(refRight);
        var uvBL = new Vector2(LeafUvLeft, LeafUvBottom);
        var uvBR = new Vector2(LeafUvRight, LeafUvBottom);
        var uvTR = new Vector2(LeafUvRight, LeafUvTop);
        var uvTL = new Vector2(LeafUvLeft, LeafUvTop);

        for (int q = 0; q < 2; q++)
        {
            float angle = (rotationDeg + q * 90f) * DegToRad;
            Vector3 right = Vector3.Normalize(Vector3.Transform(refRight, Quaternion.CreateFromAxisAngle(up, angle)));
            Vector3 normal = Vector3.Normalize(Vector3.Cross(right, up));
            Vector3 p0 = center - right * (width * 0.5f);
            Vector3 p1 = center + right * (width * 0.5f);
            Vector3 p2 = p1 + up * height;
            Vector3 p3 = p0 + up * height;
            EmitDoubleSidedQuad(vertices, indices, p0, p1, p2, p3, uvBL, uvBR, uvTR, uvTL, normal);
        }
    }

    /// <summary>Emits a quad (corners in order p0-&gt;p1-&gt;p2-&gt;p3) as two triangles, plus a
    /// second reverse-winding copy with flipped normals -- see this section's header comment
    /// on why every foliage quad is doubled rather than relying on IsTwoSided.</summary>
    // LibreMetaverse.Rendering.Vertex's Position/Normal/TexCoord are LibreMetaverse's OWN
    // Vector3/Vector2 (OpenMetaverse math types), distinct from this file's System.Numerics
    // aliases used for all the cross-product/quaternion geometry math above -- these two
    // helpers are the conversion boundary, called only where a Vertex is actually constructed.
    private static LibreMetaverse.Vector3 ToOmv(Vector3 v) => new(v.X, v.Y, v.Z);
    private static LibreMetaverse.Vector2 ToOmv(Vector2 v) => new(v.X, v.Y);

    private static void EmitDoubleSidedQuad(List<Vertex> vertices, List<ushort> indices,
        Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
        Vector2 uv0, Vector2 uv1, Vector2 uv2, Vector2 uv3, Vector3 normal)
    {
        ushort b = (ushort)vertices.Count;
        var n = ToOmv(normal);
        vertices.Add(new Vertex { Position = ToOmv(p0), Normal = n, TexCoord = ToOmv(uv0) });
        vertices.Add(new Vertex { Position = ToOmv(p1), Normal = n, TexCoord = ToOmv(uv1) });
        vertices.Add(new Vertex { Position = ToOmv(p2), Normal = n, TexCoord = ToOmv(uv2) });
        vertices.Add(new Vertex { Position = ToOmv(p3), Normal = n, TexCoord = ToOmv(uv3) });
        indices.Add(b); indices.Add((ushort)(b + 1)); indices.Add((ushort)(b + 2));
        indices.Add(b); indices.Add((ushort)(b + 2)); indices.Add((ushort)(b + 3));

        ushort b2 = (ushort)vertices.Count;
        var back = ToOmv(-normal);
        vertices.Add(new Vertex { Position = ToOmv(p0), Normal = back, TexCoord = ToOmv(uv0) });
        vertices.Add(new Vertex { Position = ToOmv(p1), Normal = back, TexCoord = ToOmv(uv1) });
        vertices.Add(new Vertex { Position = ToOmv(p2), Normal = back, TexCoord = ToOmv(uv2) });
        vertices.Add(new Vertex { Position = ToOmv(p3), Normal = back, TexCoord = ToOmv(uv3) });
        indices.Add(b2); indices.Add((ushort)(b2 + 2)); indices.Add((ushort)(b2 + 1));
        indices.Add(b2); indices.Add((ushort)(b2 + 3)); indices.Add((ushort)(b2 + 2));
    }

    /// <summary>Wraps pre-built vertices/indices into a single-<see cref="Face"/>
    /// <see cref="FacetedMesh"/>, matching <see cref="MeshFoundry.GenerateFacetedMesh"/>'s
    /// shape (empty <see cref="Profile"/>/<see cref="Path"/> -- neither is used downstream
    /// for a procedurally-generated face like this one).</summary>
    private static FacetedMesh BuildSingleFaceTreeMesh(Primitive prim, List<Vertex> vertices, List<ushort> indices)
    {
        return new FacetedMesh
        {
            Prim = prim,
            Profile = new Profile { Faces = new List<ProfileFace>(), Positions = new List<LibreMetaverse.Vector3>() },
            Path = new Path { Points = new List<PathPoint>() },
            Faces = new List<Face>
            {
                new Face { Vertices = vertices, Indices = indices, TextureFace = new Primitive.TextureEntryFace(null) }
            }
        };
    }

    /// <summary>Builds a single-<see cref="Face"/> <see cref="FacetedMesh"/> for a Linden
    /// grass prim (<see cref="PCode.Grass"/>): a handful of 2-quad billboard-cross blade
    /// clusters scattered within the prim's local XY footprint. Does not attempt to match SL's
    /// own gaussian-scatter placement (llvograss.cpp plantBlades) -- reads as "a patch of
    /// grass" rather than a white box, which is what this feature actually needs to fix.
    /// <see cref="GrassDefinition.BladeSizeX"/>/Y are multipliers on fixed base dimensions
    /// (GRASS_BLADE_BASE=0.25m wide, GRASS_BLADE_HEIGHT=0.5m tall in the source), not
    /// absolute meters -- using them directly would render some species several times too
    /// large. Deterministic per prim (seeded from <see cref="Primitive.ID"/>), same
    /// rebuild-stability reasoning as <see cref="GenerateTreeMesh"/>.</summary>
    private FacetedMesh GenerateGrassMesh(Primitive prim)
    {
        var def = prim.GetGrassDefinition();
        var rng = new Random(prim.ID.GetHashCode());
        var vertices = new List<Vertex>();
        var indices = new List<ushort>();

        float bladeWidth = GrassBladeBaseWidth * def.BladeSizeX;
        float bladeHeight = GrassBladeBaseHeight * def.BladeSizeY;

        float footprintArea = Math.Max(0.01f, prim.Scale.X * prim.Scale.Y);
        float bladeArea = Math.Max(0.01f, bladeWidth * bladeHeight);
        int clusterCount = Math.Clamp((int)MathF.Ceiling(footprintArea / bladeArea), 1, 24);

        float halfX = prim.Scale.X * 0.5f;
        float halfY = prim.Scale.Y * 0.5f;
        for (int i = 0; i < clusterCount; i++)
        {
            Vector3 center = new Vector3(
                ((float)rng.NextDouble() * 2f - 1f) * halfX,
                ((float)rng.NextDouble() * 2f - 1f) * halfY,
                0f);
            float rotationDeg = (float)rng.NextDouble() * 360f;
            EmitLeafCross(vertices, indices, center, Vector3.UnitZ, Vector3.UnitX,
                bladeWidth, bladeHeight, rotationDeg);
        }

        return BuildSingleFaceTreeMesh(prim, vertices, indices);
    }

    // ── Shared prim helpers (continued) ──────────────────────────────────────────

    /// <summary>Tessellates a single prim into a <see cref="FacetedMesh"/>.</summary>
    private async Task<FacetedMesh?> GetPrimMeshAsync(Primitive prim, CancellationToken ct,
        DetailLevel detailLevel = DetailLevel.High, DetailLevel meshLod = DetailLevel.Highest)
    {
        // Linden tree/grass: PCode takes priority over Sculpt/parametric -- neither of those
        // shape systems is meaningful for foliage (PathCurve/ProfileCurve are leftover/default
        // values, not a real prim shape), and building from them was what rendered every tree
        // and grass patch as a plain white box. Synchronous: no network fetch needed here, the
        // species texture is resolved later through the same per-face texture pipeline as any
        // other face (see AppendFaces' PCode override).
        if (prim.PrimData.PCode is PCode.Tree or PCode.NewTree)
            return GenerateTreeMesh(prim);
        if (prim.PrimData.PCode == PCode.Grass)
            return GenerateGrassMesh(prim);

        if (prim.Sculpt != null && prim.Sculpt.SculptTexture != UUID.Zero)
        {
            if (prim.Sculpt.Type != SculptType.Mesh)
            {
                // Independent timeout, matching the mesh-type branch's RequestMeshAsync
                // call below — otherwise this awaits only the outer build token, which
                // has no self-cancelling deadline, and a stalled sculpt-texture fetch
                // can hang this prim's tessellation (and everything awaiting it) forever.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var linked  = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                SKBitmap? sculptBmp;
                try
                {
                    sculptBmp = await GridTextureHelper.DownloadSkBitmapAsync(
                        client, prim.Sculpt.SculptTexture, ct: linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    sculptBmp = null; // timed out, not a real cancellation — fall through to parametric fallback
                }
                if (sculptBmp != null)
                {
                    using (sculptBmp)
                        return _mesher.GenerateFacetedSculptMesh(prim, LibreMetaverse.Imaging.Skia.SkiaTextureCodec.ToManagedImage(sculptBmp), detailLevel);
                }
                // Fallback: parametric if sculpt texture unavailable.
                return _mesher.GenerateFacetedMesh(prim, detailLevel);
            }
            else
            {
                return await DownloadMeshAsync(prim, ct, meshLod).ConfigureAwait(false);
            }
        }
        return _mesher.GenerateFacetedMesh(prim, detailLevel);
    }

    /// <summary>
    /// Packs all faces of <paramref name="mesh"/> into <paramref name="faces"/> using
    /// the supplied per-prim <paramref name="transform"/>, and expands the AABB.
    /// </summary>
    private void AppendFaces(
        FacetedMesh   mesh,
        Primitive   prim,
        Matrix4x4   transform,
        List<RawFace> faces,
        ref Vector3 bMin,
        ref Vector3 bMax,
        Matrix4x4?  faceTransformOverride = null)
    {
        var faceTransform = faceTransformOverride ?? transform;
        // Tree/grass faces' TexCoords are already final (baked by GenerateTreeMesh/
        // GenerateGrassMesh below) -- skip the planar/tiling UV transform, which is
        // meaningless for foliage and would stomp them using prim.Textures' (blank, for
        // these PCodes) default face parameters.
        bool isFoliage = prim.PrimData.PCode is PCode.Tree or PCode.NewTree or PCode.Grass;
        for (int fi = 0; fi < mesh.Faces.Count; fi++)
        {
            var face = mesh.Faces[fi];
            if (face.Vertices.Count == 0) continue;

            var texFace = prim.Textures?.GetFace((uint)fi);
            if (texFace != null && !isFoliage)
                _mesher.TransformTexCoords(face.Vertices, face.Center, texFace, prim.Scale);

            // Pack into interleaved float array: position(3) + normal(3) + uv(2) + tangent(4) = 12 floats.
            // Rent from the shared pool to avoid LOH pressure; return after faces.Add.
            int needed = face.Vertices.Count * 12;
            float[] verts = ArrayPool<float>.Shared.Rent(needed);
            var centroidSum = Vector3.Zero;
            for (int vi = 0; vi < face.Vertices.Count; vi++)
            {
                var v = face.Vertices[vi];
                int o = vi * 12;
                verts[o + 0]  = v.Position.X;
                verts[o + 1]  = v.Position.Y;
                verts[o + 2]  = v.Position.Z;
                verts[o + 3]  = v.Normal.X;
                verts[o + 4]  = v.Normal.Y;
                verts[o + 5]  = v.Normal.Z;
                verts[o + 6]  = v.TexCoord.X;
                verts[o + 7]  = v.TexCoord.Y;
                verts[o + 8]  = 0f; // tangent — filled in by ComputeTangents below
                verts[o + 9]  = 0f;
                verts[o + 10] = 0f;
                verts[o + 11] = 0f;

                // Accumulate world-space AABB for camera framing.
                var wp = Vector3.Transform(
                    new Vector3(v.Position.X, v.Position.Y, v.Position.Z), transform);
                bMin = Vector3.Min(bMin, wp);
                bMax = Vector3.Max(bMax, wp);
                centroidSum += wp;
            }
            var centroid = face.Vertices.Count > 0
                ? centroidSum * (1f / face.Vertices.Count)
                : Vector3.Zero;

            ushort[] indices = face.Indices.ToArray();
            ComputeTangents(verts, face.Vertices.Count, indices);

            float         r          = 1f, g = 1f, b = 1f, a = 1f;
            bool          fullbright = false;
            float         glow       = 0f;
            bool          hasAlpha   = false;
            UUID          texId      = UUID.Zero;
            float         shiny      = 0f;
            bool          hasBump    = false;
            FaceAlphaMode alphaMode  = FaceAlphaMode.None;
            UUID          materialId = UUID.Zero;
            UUID          renderMaterialId = UUID.Zero;
            float         alphaCutoff = 0.004f;

            if (texFace != null)
            {
                r          = texFace.RGBA.R;
                g          = texFace.RGBA.G;
                b          = texFace.RGBA.B;
                a          = texFace.RGBA.A;
                fullbright = texFace.Fullbright;
                glow       = texFace.Glow;
                hasAlpha   = a < 0.99f;
                texId      = texFace.TextureID;
                materialId = texFace.MaterialID;
                renderMaterialId = texFace.RenderMaterialID;

                shiny = texFace.Shiny switch
                {
                    Shininess.Low    => 0.24f,
                    Shininess.Medium => 0.64f,
                    Shininess.High   => 0.96f,
                    _                => 0f,
                };
                hasBump   = texFace.Bump != Bumpiness.None;
                alphaMode = hasAlpha ? FaceAlphaMode.Blend : FaceAlphaMode.None;
            }

            // Linden tree/grass prims carry no meaningful TextureEntry -- texFace above is
            // null or a blank default (which is what was rendering as a plain white box
            // before tree/grass mesh generation existed). Override with the species texture
            // and alpha-masked (not blended) cutout rendering, matching how the SL viewer
            // treats foliage: opaque-pass depth-write with a shader discard, not a sorted
            // translucent draw -- see GenerateTreeMesh/GenerateGrassMesh's own callers.
            if (prim.PrimData.PCode is PCode.Tree or PCode.NewTree or PCode.Grass)
            {
                texId = prim.PrimData.PCode == PCode.Grass
                    ? prim.GetGrassDefinition().TextureId
                    : prim.GetTreeDefinition().TextureId;
                r = g = b = a = 1f;
                fullbright = false;
                glow = 0f;
                shiny = 0f;
                hasBump = false;
                materialId = UUID.Zero;
                renderMaterialId = UUID.Zero;
                hasAlpha = false; // Mask, not Blend -- opaque-pass cutout, see comment above
                alphaMode = FaceAlphaMode.Mask;
                alphaCutoff = 0.5f; // foliage cutout textures want a firm edge, not the 0.004 near-zero default
            }

            // Skip fully-invisible faces — alpha at or below this threshold means
            // the face will never contribute visible pixels (mirrors SL viewer logic).
            if (a <= 0.01f) continue;

            faces.Add(new RawFace(verts, needed, indices,
                new Vector4(r, g, b, a), fullbright, glow, hasAlpha, texId, faceTransform,
                prim.LocalID, fi, centroid,
                Shiny: shiny, HasBump: hasBump, AlphaMode: alphaMode, AlphaCutoff: alphaCutoff,
                MaterialId: materialId, RenderMaterialId: renderMaterialId,
                IsMirror: prim.ReflectionProbe?.IsMirror == true));
        }
    }

    /// <summary>
    /// Computes per-vertex tangents (vec4: xyz = tangent, w = handedness ±1) and writes
    /// them into slots 8-11 of the interleaved vertex buffer (stride 12 floats per vertex).
    /// Uses the UV-based Lengyel method so tangents are consistent with the surface's UV mapping,
    /// including mirrored UV islands where screen-space derivatives give the wrong handedness.
    /// </summary>
    internal static void ComputeTangents(float[] verts, int vertCount, ushort[] indices)
    {
        var tanAccum = new Vector3[vertCount];
        var bitAccum = new Vector3[vertCount];

        for (int i = 0; i < indices.Length; i += 3)
        {
            int i0 = indices[i], i1 = indices[i + 1], i2 = indices[i + 2];
            int o0 = i0 * 12, o1 = i1 * 12, o2 = i2 * 12;

            var p0 = new Vector3(verts[o0], verts[o0 + 1], verts[o0 + 2]);
            var p1 = new Vector3(verts[o1], verts[o1 + 1], verts[o1 + 2]);
            var p2 = new Vector3(verts[o2], verts[o2 + 1], verts[o2 + 2]);

            float du1 = verts[o1 + 6] - verts[o0 + 6];
            float dv1 = verts[o1 + 7] - verts[o0 + 7];
            float du2 = verts[o2 + 6] - verts[o0 + 6];
            float dv2 = verts[o2 + 7] - verts[o0 + 7];

            float r = du1 * dv2 - du2 * dv1;
            if (MathF.Abs(r) < 1e-8f) continue;
            float inv = 1f / r;

            var e1  = p1 - p0;
            var e2  = p2 - p0;
            var tan = (e1 * dv2 - e2 * dv1) * inv;
            var bit = (e2 * du1 - e1 * du2) * inv;

            tanAccum[i0] += tan; tanAccum[i1] += tan; tanAccum[i2] += tan;
            bitAccum[i0] += bit; bitAccum[i1] += bit; bitAccum[i2] += bit;
        }

        for (int vi = 0; vi < vertCount; vi++)
        {
            int o = vi * 12;
            var n = new Vector3(verts[o + 3], verts[o + 4], verts[o + 5]);
            var t = tanAccum[vi];
            var b = bitAccum[vi];

            var tOrth = t - n * Vector3.Dot(n, t);
            float len  = tOrth.Length();
            // Degenerate or not a number (a mesh can carry NaN normals or texture
            // coordinates): leave as zero, which falls back to screen-space tangents.
            if (!(len >= 1e-6f)) continue;
            tOrth /= len;

            float w = Vector3.Dot(Vector3.Cross(n, tOrth), b) < 0f ? -1f : 1f;

            verts[o + 8]  = tOrth.X;
            verts[o + 9]  = tOrth.Y;
            verts[o + 10] = tOrth.Z;
            verts[o + 11] = w;
        }
    }

    // ── Attachment tessellation ───────────────────────────────────────────────────

    /// <summary>
    /// Tessellates an attachment linkset and downloads its textures.
    /// <paramref name="attachJointMatrix"/> is the precomputed world matrix for the
    /// attachment joint (bone world matrix combined with the attachment-point default
    /// offset and rotation from <c>avatar_lad.xml</c>).
    /// </summary>
    /// <returns>
    /// Tuple with the built faces, a parallel list of per-face rigged skin data
    /// (null entries for non-rigged rigid faces), and the world-space AABB.
    /// </returns>
    internal async Task<(List<PrimRenderFace> faces, List<AttachmentRiggedSkin?> riggedSkins, Vector3 bMin, Vector3 bMax)>
        BuildAttachmentFacesAsync(
            IReadOnlyList<Primitive> prims,
            Matrix4x4                attachJointMatrix,
            IProgress<string>?       progress,
            CancellationToken        ct,
            Func<UUID, UUID>?        bakedTexResolver    = null,
            uint                     rootLocalId         = 0,
            IProgress<SceneTexturePatch>? texturePatch   = null)
    {
        var (rawFaces, riggedSkins, bMin, bMax) = await TessellateAttachmentAsync(
            prims, attachJointMatrix, progress, ct, bakedTexResolver).ConfigureAwait(false);

        if (rawFaces.Count == 0)
            return ([], [], bMin, bMax);

        var materials    = await FetchMaterialsAsync(rawFaces, ct).ConfigureAwait(false);
        var pbrMaterials = await FetchPBRMaterialsAsync(rawFaces, ct).ConfigureAwait(false);
        var faces        = BuildFacesWithoutTextures(rawFaces, materials, pbrMaterials);

        int texCount = CountUniqueTextures(rawFaces, materials, pbrMaterials);
        if (texCount > 0 && texturePatch != null)
        {
            progress?.Report($"Loading attachment textures (0 / {texCount})…");
            _ = StreamTexturesAsync(rawFaces, faces, rootLocalId, texCount, progress,
                                    texturePatch, materials, pbrMaterials, ct,
                                    texturePriority: AttachmentTexturePriority);
        }

        return (faces, riggedSkins, bMin, bMax);
    }

    /// <summary>
    /// Tessellates each prim in <paramref name="prims"/> into <see cref="RawFace"/>
    /// entries positioned in avatar-local space via <paramref name="attachJointMatrix"/>.
    /// <paramref name="prims"/>[0] must be the root prim of the attachment linkset.
    /// </summary>
    /// <remarks>
    /// Rigged/fitted mesh faces (those with per-vertex skin weights in the mesh asset)
    /// are emitted with <see cref="RawFace.Transform"/> = identity and vertices already
    /// multiplied by the mesh's BindShapeMatrix.  Their prim transform and the
    /// attachment joint matrix are ignored — placement is driven entirely by the
    /// avatar skeleton via the returned <see cref="AttachmentRiggedSkin"/>.
    /// </remarks>
    private async Task<(List<RawFace> rawFaces, List<AttachmentRiggedSkin?> riggedSkins, Vector3 bMin, Vector3 bMax)>
        TessellateAttachmentAsync(
            IReadOnlyList<Primitive> prims,
            Matrix4x4                attachJointMatrix,
            IProgress<string>?       progress,
            CancellationToken        ct,
            Func<UUID, UUID>?        bakedTexResolver = null)
    {
        var rawFaces    = new List<RawFace>();
        var riggedSkins = new List<AttachmentRiggedSkin?>();
        var bMin        = new Vector3(float.MaxValue);
        var bMax        = new Vector3(float.MinValue);

        if (prims.Count == 0)
            return (rawFaces, riggedSkins, bMin, bMax);

        var root      = prims[0];
        var rootScale = new Vector3(root.Scale.X,    root.Scale.Y,    root.Scale.Z);
        var rootRot   = new Quaternion(root.Rotation.X, root.Rotation.Y, root.Rotation.Z, root.Rotation.W);
        var rootPos   = new Vector3(root.Position.X, root.Position.Y, root.Position.Z);

        // Root prim: scale → rotate → translate by user offset → attachment joint transform.
        var rootWorldMatrix = Matrix4x4.CreateScale(rootScale)
                            * Matrix4x4.CreateFromQuaternion(rootRot)
                            * Matrix4x4.CreateTranslation(rootPos)
                            * attachJointMatrix;

        // Child prims are positioned in root-orientation space; root scale is NOT inherited
        // (SL linkset semantics: child positions are in metres relative to root centre).
        var linkSpaceToWorld = Matrix4x4.CreateFromQuaternion(rootRot)
                             * Matrix4x4.CreateTranslation(rootPos)
                             * attachJointMatrix;

        for (int pi = 0; pi < prims.Count; pi++)
        {
            ct.ThrowIfCancellationRequested();
            var prim = prims[pi];

            var mesh = await GetPrimMeshAsync(prim, ct, DetailLevel.High).ConfigureAwait(false);
            if (mesh == null)
            {
                Logger.Log($"[AttachPrimSkip] linkset prim {prim.LocalID} (pcode={prim.PrimData.PCode}, " +
                    $"sculptType={prim.Sculpt?.Type.ToString() ?? "none"}) — GetPrimMeshAsync returned null, " +
                    "this prim will not render.",
                    Microsoft.Extensions.Logging.LogLevel.Warning, client);
                continue;
            }

            Matrix4x4 transform;
            if (pi == 0)
            {
                transform = rootWorldMatrix;
            }
            else
            {
                var childScale = new Vector3(prim.Scale.X,    prim.Scale.Y,    prim.Scale.Z);
                var childRot   = new Quaternion(prim.Rotation.X, prim.Rotation.Y, prim.Rotation.Z, prim.Rotation.W);
                var childPos   = new Vector3(prim.Position.X, prim.Position.Y, prim.Position.Z);
                transform = Matrix4x4.CreateScale(childScale)
                          * Matrix4x4.CreateFromQuaternion(childRot)
                          * Matrix4x4.CreateTranslation(childPos)
                          * linkSpaceToWorld;
            }

            AppendAttachmentFaces(mesh, prim, transform, rawFaces, riggedSkins,
                                  ref bMin, ref bMax, bakedTexResolver);
        }

        if (rawFaces.Count == 0 || bMin.X >= float.MaxValue)
        {
            bMin = new Vector3(-0.5f);
            bMax = new Vector3( 0.5f);
        }

        return (rawFaces, riggedSkins, bMin, bMax);
    }

    /// <summary>
    /// Attachment-specific face packing.  Delegates to <see cref="AppendFaces"/> for
    /// rigid faces; for rigged faces (those carrying per-vertex skin weights) it
    /// bypasses the prim transform, applies only the mesh's <c>BindShapeMatrix</c>,
    /// and emits a parallel <see cref="AttachmentRiggedSkin"/> entry.
    /// </summary>
    private void AppendAttachmentFaces(
        FacetedMesh                    mesh,
        Primitive                      prim,
        Matrix4x4                      transform,
        List<RawFace>                  faces,
        List<AttachmentRiggedSkin?>    riggedSkins,
        ref Vector3                    bMin,
        ref Vector3                    bMax,
        Func<UUID, UUID>?              bakedTexResolver = null)
    {
        // Non-rigged meshes: reuse the shared rigid path.
        if (mesh.SkinData == null || mesh.SkinData.JointNames.Length == 0)
        {
            int before = faces.Count;
            AppendFaces(mesh, prim, transform, faces, ref bMin, ref bMax);
            for (int i = before; i < faces.Count; i++) riggedSkins.Add(null);
            return;
        }

        // Pre-build per-joint InvBindMatrices once per submission — shared across all
        // faces of this mesh.  The skinning formula we use is
        //   v_anim = v_bind × invBind × animBone
        // where v_bind = BindShapeMatrix × raw_vertex (so BindShapeMatrix is baked into
        // the vertex, not into invBind).
        var jointInvBind = RiggedSkinMath.BuildInvBindMatrices(mesh.SkinData);
        var meshId       = prim.Sculpt?.SculptTexture ?? UUID.Zero;

        // Raw joint-position-override candidates carried by this mesh's own skin block
        // (AltInverseBindMatrices), if any. Threshold-filtering against the avatar's
        // default skeleton and mesh_id-based conflict resolution happen later in
        // AvatarMeshBuilder.BuildAsync, which has the skeleton and sees every attachment —
        // this only extracts what one mesh, in isolation, is offering.
        var jointOverrides = RiggedSkinMath.ExtractJointPositionOverrides(mesh.SkinData);

        // Use the stored BindShapeMatrix from the mesh asset.  The IBM was baked by the
        // exporter as Invert(bone_world × Scale(s)), so IBM.Row0.Length = 1/s = 39.37.
        // The stored BSM encodes the mesh's PositionDomain-to-world-space mapping:
        // its scale converts from the normalised [-0.5, 0.5] decoded vertex range to the
        // per-axis prim dimensions, and its translation carries the mesh centre offset so
        // that v_bind × IBM × bone_world places vertices at the correct avatar-space Z.
        // Using a uniform Scale(0.0254) instead would discard the translation and give
        // v_anim ≈ v_raw (dress rendered at origin, not on the avatar).
        var bindShape = RiggedSkinMath.FloatsToMatrix(mesh.SkinData.BindShapeMatrix);

        for (int fi = 0; fi < mesh.Faces.Count; fi++)
        {
            var face = mesh.Faces[fi];
            if (face.Vertices.Count == 0) continue;

            var texFace = prim.Textures?.GetFace((uint)fi);
            if (texFace != null)
                _mesher.TransformTexCoords(face.Vertices, face.Center, texFace, prim.Scale);

            // Face has no per-vertex weights: treat as rigid (uses prim transform).
            if (face.Weights == null || face.Weights.Count == 0)
            {
                int before = faces.Count;
                AppendSingleFace(mesh, fi, prim, transform, faces, ref bMin, ref bMax);
                for (int i = before; i < faces.Count; i++) riggedSkins.Add(null);
                continue;
            }

            // Rigged face: bake BindShapeMatrix into the vertex so v_bind is in the
            // mesh's bind-space (matches the SL viewer's applyBindShape step).
            int      nv      = face.Vertices.Count;
            int      nv8     = nv * 12;
            float[]  verts   = ArrayPool<float>.Shared.Rent(nv8);
            var      centSum = Vector3.Zero;
            int      nv4     = nv * 4;
            int[]    joints  = new int  [nv4];
            float[]  weights = new float[nv4];

            for (int vi = 0; vi < nv; vi++)
            {
                var v = face.Vertices[vi];
                var bp = Vector4.Transform(
                    new Vector4(v.Position.X, v.Position.Y, v.Position.Z, 1f), bindShape);
                var bn = Vector4.Transform(
                    new Vector4(v.Normal.X, v.Normal.Y, v.Normal.Z, 0f), bindShape);

                int o = vi * 12;
                verts[o    ] = bp.X; verts[o + 1] = bp.Y; verts[o + 2] = bp.Z;
                verts[o + 3] = bn.X; verts[o + 4] = bn.Y; verts[o + 5] = bn.Z;
                verts[o + 6] = v.TexCoord.X;
                verts[o + 7] = v.TexCoord.Y;
                // tangents 8-11 computed after this loop via ComputeTangents

                // Bind-space AABB (rigged faces don't use a prim transform, so the bind-space
                // position IS the avatar-local resting position — good enough for framing).
                var wp = new Vector3(bp.X, bp.Y, bp.Z);
                bMin = Vector3.Min(bMin, wp);
                bMax = Vector3.Max(bMax, wp);
                centSum += wp;

                var vw = vi < face.Weights.Count ? face.Weights[vi] : default;
                int si = vi * 4;
                joints[si]     = vw.Joint0;  weights[si]     = vw.Weight0;
                joints[si + 1] = vw.Joint1;  weights[si + 1] = vw.Weight1;
                joints[si + 2] = vw.Joint2;  weights[si + 2] = vw.Weight2;
                joints[si + 3] = vw.Joint3;  weights[si + 3] = vw.Weight3;

                RiggedSkinMath.NormalizeSkinWeights(mesh.SkinData.JointNames.Length,
                    ref joints[si],     ref weights[si],
                    ref joints[si + 1], ref weights[si + 1],
                    ref joints[si + 2], ref weights[si + 2],
                    ref joints[si + 3], ref weights[si + 3]);
            }

            var centroid = centSum * (1f / nv);
            ushort[] indices = face.Indices.ToArray();
            ComputeTangents(verts, nv, indices);

            // Extract TE colour / material / alpha — same logic as AppendFaces.
            float r = 1f, g = 1f, b = 1f, a = 1f;
            bool  fullbright = false;
            float glow       = 0f;
            bool  hasAlpha   = false;
            UUID  texId      = UUID.Zero;
            float shiny      = 0f;
            bool  hasBump    = false;
            FaceAlphaMode alphaMode = FaceAlphaMode.None;
            UUID  materialId = UUID.Zero;
            UUID  renderMaterialId = UUID.Zero;
            if (texFace != null)
            {
                r = texFace.RGBA.R; g = texFace.RGBA.G; b = texFace.RGBA.B; a = texFace.RGBA.A;
                fullbright = texFace.Fullbright;
                glow       = texFace.Glow;
                hasAlpha   = a < 0.99f;
                texId      = texFace.TextureID;
                if (bakedTexResolver != null) texId = bakedTexResolver(texId);
                materialId = texFace.MaterialID;
                renderMaterialId = texFace.RenderMaterialID;
                shiny = texFace.Shiny switch
                {
                    Shininess.Low    => 0.24f,
                    Shininess.Medium => 0.64f,
                    Shininess.High   => 0.96f,
                    _                => 0f,
                };
                hasBump   = texFace.Bump != Bumpiness.None;
                alphaMode = hasAlpha ? FaceAlphaMode.Blend : FaceAlphaMode.None;
            }
            // Fully-invisible rigged faces are still kept when they carry joint-position
            // overrides: some creators attach a fully-transparent rigged mesh purely to
            // inject skeleton corrections (no visible geometry at all). riggedSkins[i] must
            // stay index-aligned with faces[i] (see AvatarMeshBuilder.BuildAsync's merge
            // loop), so the override can only survive by keeping this (invisible) face.
            if (a <= 0.01f && jointOverrides.Length == 0) continue;

            faces.Add(new RawFace(verts, nv8, indices,
                new Vector4(r, g, b, a), fullbright, glow, hasAlpha, texId,
                Matrix4x4.Identity,          // rigged faces: drawn in avatar-local bind space
                prim.LocalID, fi, centroid,
                Shiny: shiny, HasBump: hasBump, AlphaMode: alphaMode,
                MaterialId: materialId, RenderMaterialId: renderMaterialId,
                IsMirror: prim.ReflectionProbe?.IsMirror == true));
            riggedSkins.Add(new AttachmentRiggedSkin
            {
                JointNames             = mesh.SkinData.JointNames,
                InvBindMatrices        = jointInvBind,
                Joints                 = joints,
                Weights                = weights,
                MeshId                 = meshId,
                JointPositionOverrides = jointOverrides,
                LockScaleIfJointPosition = mesh.SkinData.LockScaleIfJointPosition,
            });
        }
    }

    /// <summary>
    /// Packs a single face (by index) through the same pipeline as <see cref="AppendFaces"/>.
    /// Used when a rigged mesh contains mixed rigid + rigged faces.
    /// </summary>
    private void AppendSingleFace(
        FacetedMesh   mesh,
        int           faceIndex,
        Primitive     prim,
        Matrix4x4     transform,
        List<RawFace> faces,
        ref Vector3   bMin,
        ref Vector3   bMax)
    {
        // Build a temporary single-face FacetedMesh view and forward.  This keeps all of
        // the TE/material extraction in AppendFaces authoritative without duplicating it.
        var singleFaceMesh = new FacetedMesh
        {
            Prim    = mesh.Prim,
            Path    = mesh.Path,
            Profile = mesh.Profile,
            Faces   = new List<Face> { mesh.Faces[faceIndex] },
        };
        int before = faces.Count;
        AppendFaces(singleFaceMesh, prim, transform, faces, ref bMin, ref bMax);
        // Patch the face index so downstream renders refer to the correct face on the prim.
        for (int i = before; i < faces.Count; i++)
        {
            faces[i] = faces[i] with { FaceIndex = faceIndex };
        }
    }

}
