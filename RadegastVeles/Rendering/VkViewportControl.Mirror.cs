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

// Mirror prims ("hero probes" in SL C++ terms): a Reflection Probe object
// (Primitive.ReflectionProbe) with its IsMirror flag set renders a real-time planar mirror
// reflection on its own faces, in addition to the general ambient-lighting role Reflection
// Probes otherwise play (not yet built -- see the "reflection probes" item on this client's own
// feature backlog). v1 scope, all deliberate cuts, not oversights:
//   - At most ONE active mirror per panel per frame (the nearest registered one to the camera).
//     Real multi-mirror scenes exist but are rare; this avoids N reflection pre-passes per frame.
//   - The mirror plane is derived from the WHOLE object's world position + local +Z axis --
//     there is no per-face mirror plane, matching the common case of a single flat mirror prim.
//     A moving/rotating mirror object's plane is fixed at build time, not tracked live.
//   - The pre-pass redraws the MAIN camera's already-culled visible-face lists (same technique
//     VkPrimPipeline.Ssr's redraw already uses for a same-camera effect -- see its own call site
//     in RenderFrame), not an independently-culled reflection frustum the way water's own
//     reflection pass is. A mirror can therefore show geometry at the edge of the main camera's
//     view that it wouldn't truly see (or vice versa) -- an acceptable approximation for a
//     typically small, nearby mirror surface; water's wide-area reflection could not get away
//     with this same shortcut.
//   - Gated on BOTH VkGraphicsTier (Medium/High, same posture as SSR -- an extra full scene
//     redraw is comparably expensive) and the region's MirrorsEnabled simulator feature, mirroring
//     upstream's own LLHeroProbeManager::update gate.

using System;
using System.Collections.Concurrent;
using System.Numerics;
using Avalonia;
using Silk.NET.Vulkan;

namespace Radegast.Veles.Rendering;

public partial class VkViewportControl
{
    private const uint MirrorReflSize = 512;

    private RenderPass _mirrorReflRenderPass;
    private Image _mirrorReflColorImage;
    private DeviceMemory _mirrorReflColorMemory;
    private ImageView _mirrorReflColorView;
    private Sampler _mirrorReflColorSampler;
    private Image _mirrorReflDepthImage;
    private DeviceMemory _mirrorReflDepthMemory;
    private ImageView _mirrorReflDepthView;
    private Framebuffer _mirrorReflFramebuffer;
    private bool _mirrorTargetReady;

    // Second FrameSet/PassSet instance for the mirrored camera, same reason water's own
    // _frameSetsRefl can't share _frameSets: its PerFrame UBO is overwritten with a different
    // View/ViewInv each frame, so it needs its own backing buffer/descriptor set entirely. Created
    // lazily on first use (see EnsureMirrorReflectionTarget), not unconditionally at panel init --
    // most panels never have an active mirror.
    private VkPrimDescriptorSets? _frameSetsMirror;

    /// <summary>
    /// Registered mirror-flagged scene objects: sceneKey -> (world position, world +Z axis as the
    /// mirror plane's point/normal). Written from the build (streamer) thread via
    /// <see cref="RegisterMirrorObject"/>/removed via <see cref="RemoveSceneObject"/>, read on the
    /// render thread once per frame to pick the active mirror -- <see cref="ConcurrentDictionary{TKey,TValue}"/>
    /// for the same cross-thread-write reason as <see cref="_windSwayObjects"/>.
    /// </summary>
    private readonly ConcurrentDictionary<ulong, (Vector3 Position, Vector3 Normal)> _mirrorObjects = new();

    /// <summary>
    /// User toggle for mirror-prim reflections. Default <c>false</c>, same posture as
    /// <see cref="SsrEnabled"/>: an extra full-scene redraw, opt-in pending real-world visual
    /// validation. Also gated per-frame on <see cref="VkGraphicsTier"/> (Medium/High only) and the
    /// current region's <c>MirrorsEnabled</c> simulator feature -- see this file's own header
    /// comment.
    /// </summary>
    public bool MirrorReflectionsEnabled { get; set; }

    /// <summary>Registers (or re-registers, on rebuild) <paramref name="sceneKey"/> as a mirror
    /// plane: <paramref name="position"/>/<paramref name="normal"/> are the object's world
    /// position and local +Z axis at build time (see this file's own header comment on why a
    /// moving mirror isn't tracked live). <paramref name="normal"/> need not be pre-normalized.
    /// Thread-safe; actual mirror rendering only ever runs on the render thread.</summary>
    public void RegisterMirrorObject(ulong sceneKey, Vector3 position, Vector3 normal)
    {
        var n = normal.LengthSquared() > 1e-10f ? Vector3.Normalize(normal) : Vector3.UnitZ;
        _mirrorObjects[sceneKey] = (position, n);
    }

    /// <summary>Removes a previously-registered mirror plane. No-op if <paramref name="sceneKey"/>
    /// was never registered (the common case -- most scene objects aren't mirrors).</summary>
    public void UnregisterMirrorObject(ulong sceneKey) => _mirrorObjects.TryRemove(sceneKey, out _);

    /// <summary>
    /// Row-vector-convention (matches every other matrix in this port -- see VkPerFrameUbo's own
    /// "Matrix upload convention" note) affine reflection across the plane through
    /// <paramref name="planePoint"/> with unit normal <paramref name="planeNormalUnit"/>:
    /// <c>x' = x - 2*(N . x - d)*N</c> where <c>d = N . planePoint</c>, expressed as <c>v' = v * M</c>.
    /// Specializes to water's own fixed <c>N = (0,0,1)</c> Z-mirror matrix when given that normal
    /// (verified by hand) -- this is that same construction generalized to an arbitrary plane.
    /// </summary>
    private static Matrix4x4 CreatePlaneReflectionMatrix(Vector3 planePoint, Vector3 planeNormalUnit)
    {
        var n = planeNormalUnit;
        float d = Vector3.Dot(n, planePoint);
        float nx = n.X, ny = n.Y, nz = n.Z;
        return new Matrix4x4(
            1f - 2f * nx * nx, -2f * nx * ny, -2f * nx * nz, 0f,
            -2f * nx * ny, 1f - 2f * ny * ny, -2f * ny * nz, 0f,
            -2f * nx * nz, -2f * ny * nz, 1f - 2f * nz * nz, 0f,
            2f * d * nx, 2f * d * ny, 2f * d * nz, 1f);
    }

    /// <summary>Fixed 512x512 colour+depth target, created lazily the first time a mirror
    /// actually needs to render (unlike water's own always-created-at-init target: most panels
    /// never have an active mirror, so most panels should never pay for this). Identical shape to
    /// <see cref="CreateWaterReflectionTarget"/> -- see that method's own doc comment for why
    /// <see cref="VkRenderPass.CreateGBufferPass"/>'s layout is the right one to reuse here too.
    /// Idempotent: a no-op once already created (size is fixed, unlike the panel's own resizable
    /// targets, so there is no resize case to handle).</summary>
    private unsafe void EnsureMirrorReflectionTarget(VkContext vk)
    {
        if (_mirrorTargetReady) return;

        _mirrorReflRenderPass = VkRenderPass.CreateGBufferPass(vk, Format.R8G8B8A8Unorm, Format.D32Sfloat);

        var colorInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            Extent = new Extent3D(MirrorReflSize, MirrorReflSize, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        vk.Api.CreateImage(vk.Device, in colorInfo, null, out _mirrorReflColorImage).ThrowOnError();
        vk.Api.GetImageMemoryRequirements(vk.Device, _mirrorReflColorImage, out var colorReq);
        var colorAlloc = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = colorReq.Size,
            MemoryTypeIndex = (uint)VkMemoryHelper.FindSuitableMemoryTypeIndex(vk.Api, vk.PhysicalDevice, colorReq.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        vk.Api.AllocateMemory(vk.Device, in colorAlloc, null, out _mirrorReflColorMemory).ThrowOnError();
        vk.Api.BindImageMemory(vk.Device, _mirrorReflColorImage, _mirrorReflColorMemory, 0).ThrowOnError();
        var colorViewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _mirrorReflColorImage,
            ViewType = ImageViewType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
        };
        vk.Api.CreateImageView(vk.Device, in colorViewInfo, null, out _mirrorReflColorView).ThrowOnError();

        var colorSamplerInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Linear,
            MinFilter = Filter.Linear,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MinLod = 0,
            MaxLod = 0
        };
        vk.Api.CreateSampler(vk.Device, in colorSamplerInfo, null, out _mirrorReflColorSampler).ThrowOnError();

        var depthInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.D32Sfloat,
            Extent = new Extent3D(MirrorReflSize, MirrorReflSize, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.DepthStencilAttachmentBit | ImageUsageFlags.SampledBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        vk.Api.CreateImage(vk.Device, in depthInfo, null, out _mirrorReflDepthImage).ThrowOnError();
        vk.Api.GetImageMemoryRequirements(vk.Device, _mirrorReflDepthImage, out var depthReq);
        var depthAlloc = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = depthReq.Size,
            MemoryTypeIndex = (uint)VkMemoryHelper.FindSuitableMemoryTypeIndex(vk.Api, vk.PhysicalDevice, depthReq.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        vk.Api.AllocateMemory(vk.Device, in depthAlloc, null, out _mirrorReflDepthMemory).ThrowOnError();
        vk.Api.BindImageMemory(vk.Device, _mirrorReflDepthImage, _mirrorReflDepthMemory, 0).ThrowOnError();
        var depthViewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _mirrorReflDepthImage,
            ViewType = ImageViewType.Type2D,
            Format = Format.D32Sfloat,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 0, 1, 0, 1)
        };
        vk.Api.CreateImageView(vk.Device, in depthViewInfo, null, out _mirrorReflDepthView).ThrowOnError();

        var attachments = stackalloc ImageView[2] { _mirrorReflColorView, _mirrorReflDepthView };
        var fbInfo = new FramebufferCreateInfo
        {
            SType = StructureType.FramebufferCreateInfo,
            RenderPass = _mirrorReflRenderPass,
            AttachmentCount = 2,
            PAttachments = attachments,
            Width = MirrorReflSize,
            Height = MirrorReflSize,
            Layers = 1
        };
        vk.Api.CreateFramebuffer(vk.Device, in fbInfo, null, out _mirrorReflFramebuffer).ThrowOnError();

        _frameSetsMirror = new VkPrimDescriptorSets(vk, _prim!, _placeholders!);

        // Bind the real target into the MAIN FrameSet(s)' binding 7 right away -- UpdateHdriTexture's
        // own sibling discipline: rewrite-on-(re)creation-only, never per-frame. Until this call,
        // uMirrorReflectionTex read the Black placeholder written at panel init.
        _frameSets!.UpdateMirrorReflectionTex(MirrorReflectionDescriptorImageInfo);
        _frameSetsRefl?.UpdateMirrorReflectionTex(MirrorReflectionDescriptorImageInfo);

        _mirrorTargetReady = true;
    }

    private DescriptorImageInfo MirrorReflectionDescriptorImageInfo => new()
    {
        ImageLayout = ImageLayout.ShaderReadOnlyOptimal,
        ImageView = _mirrorReflColorView,
        Sampler = _mirrorReflColorSampler
    };

    private unsafe void DestroyMirrorReflectionTarget(VkContext vk)
    {
        if (!_mirrorTargetReady) return;
        _frameSetsMirror?.Dispose(); _frameSetsMirror = null;
        if (_mirrorReflFramebuffer.Handle != 0) vk.Api.DestroyFramebuffer(vk.Device, _mirrorReflFramebuffer, null);
        if (_mirrorReflColorSampler.Handle != 0) vk.Api.DestroySampler(vk.Device, _mirrorReflColorSampler, null);
        if (_mirrorReflColorView.Handle != 0) vk.Api.DestroyImageView(vk.Device, _mirrorReflColorView, null);
        if (_mirrorReflColorImage.Handle != 0) vk.Api.DestroyImage(vk.Device, _mirrorReflColorImage, null);
        if (_mirrorReflColorMemory.Handle != 0) vk.Api.FreeMemory(vk.Device, _mirrorReflColorMemory, null);
        if (_mirrorReflDepthView.Handle != 0) vk.Api.DestroyImageView(vk.Device, _mirrorReflDepthView, null);
        if (_mirrorReflDepthImage.Handle != 0) vk.Api.DestroyImage(vk.Device, _mirrorReflDepthImage, null);
        if (_mirrorReflDepthMemory.Handle != 0) vk.Api.FreeMemory(vk.Device, _mirrorReflDepthMemory, null);
        if (_mirrorReflRenderPass.Handle != 0) vk.Api.DestroyRenderPass(vk.Device, _mirrorReflRenderPass, null);
        _mirrorReflFramebuffer = default; _mirrorReflColorSampler = default;
        _mirrorReflColorView = default; _mirrorReflColorImage = default; _mirrorReflColorMemory = default;
        _mirrorReflDepthView = default; _mirrorReflDepthImage = default; _mirrorReflDepthMemory = default;
        _mirrorReflRenderPass = default;
        _mirrorTargetReady = false;
    }

    /// <summary>
    /// Records the mirror-reflection pre-pass: redraws <see cref="_mainOpaqueVisible"/>/
    /// <see cref="_mainSceneOpaqueVisible"/> (the MAIN camera's already-culled lists -- see this
    /// file's own header comment on why no independent reflection-frustum query is done here,
    /// unlike water's) through <see cref="VkPrimPipeline.ReflOpaque"/> with
    /// <see cref="_frameSetsMirror"/>'s reflected-camera descriptor set. Caller has already
    /// written this frame's mirrored View/ViewInv/HasSsao=0 into <see cref="_frameSetsMirror"/>'s
    /// UBO. Restores viewport/scissor to <paramref name="pixelSize"/> before returning, same
    /// reasoning as <see cref="RenderShadowPass"/>/<see cref="RenderWaterReflectionPass"/>.
    /// </summary>
    private unsafe void RenderMirrorReflectionPass(VkContext vk, CommandBuffer cmd, PixelSize pixelSize,
        int mainOpaqueCount, int mainSceneOpaqueCount)
    {
        var clearValues = stackalloc ClearValue[2]
        {
            new ClearValue { Color = new ClearColorValue { Float32_0 = 0.39f, Float32_1 = 0.58f, Float32_2 = 0.93f, Float32_3 = 1f } },
            new ClearValue { DepthStencil = new ClearDepthStencilValue { Depth = 1f, Stencil = 0 } }
        };
        var beginInfo = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = _mirrorReflRenderPass,
            Framebuffer = _mirrorReflFramebuffer,
            RenderArea = new Rect2D(new Offset2D(0, 0), new Extent2D(MirrorReflSize, MirrorReflSize)),
            ClearValueCount = 2,
            PClearValues = clearValues
        };
        vk.Api.CmdBeginRenderPass(cmd, in beginInfo, SubpassContents.Inline);

        var reflViewport = new Viewport { X = 0, Y = 0, Width = MirrorReflSize, Height = MirrorReflSize, MinDepth = 0, MaxDepth = 1 };
        vk.Api.CmdSetViewport(cmd, 0, 1, in reflViewport);
        var reflScissor = new Rect2D { Offset = new Offset2D(0, 0), Extent = new Extent2D(MirrorReflSize, MirrorReflSize) };
        vk.Api.CmdSetScissor(cmd, 0, 1, &reflScissor);

        vk.Api.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, _prim!.ReflOpaque);
        var frameAndPassSets = stackalloc DescriptorSet[2] { _frameSetsMirror!.FrameSet, _frameSetsMirror.PassSet };
        vk.Api.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, _prim.Layout, 0, 2, frameAndPassSets, 0, null);

        if (mainOpaqueCount > 0) DrawFaces(vk, cmd, _mainOpaqueVisible, baseIndex: 0);
        if (mainSceneOpaqueCount > 0) DrawFaces(vk, cmd, _mainSceneOpaqueVisible, baseIndex: mainOpaqueCount);

        vk.Api.CmdEndRenderPass(cmd);

        RestoreMainViewportScissor(vk, cmd, pixelSize);
    }
}
