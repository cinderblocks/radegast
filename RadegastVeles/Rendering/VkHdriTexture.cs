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

// Single-mip RGBA16F equirectangular texture for "HDRI Local Preview" (see atmosphere.glsl's
// atmSampleHdri). Holds ONE loaded HDRI at a time -- there is no resize-in-place, a new file can
// be any resolution, so loading a different one means disposing this instance and constructing a
// new one. Radiance .hdr only (RadianceHdrDecoder), not OpenEXR: upstream's own HDRI Local
// Preview uses OpenEXR, but that needs a native codec per platform (see c1bde75768's own
// autobuild/CMake plumbing for it) where Radiance .hdr -- the format most downloadable
// equirectangular HDRIs (Poly Haven etc.) actually ship in -- decodes with pure C# and zero new
// native dependencies. Documented scope cut, not an oversight.

using System;
using Silk.NET.Vulkan;
using Image = Silk.NET.Vulkan.Image;

namespace Radegast.Veles.Rendering;

internal sealed unsafe class VkHdriTexture : IDisposable
{
    public int Width { get; }
    public int Height { get; }

    // Defensive cap, not a real device-limit query (maxImageDimension2D is almost always >=
    // this on anything Veles's own GPU-tier system targets) -- just a guard against an absurd
    // or corrupt file trying to allocate tens of gigabytes.
    private const int MaxDimension = 8192;

    private readonly VkContext _vk;
    private Image _image;
    private DeviceMemory _memory;
    private ImageView _view;
    private Sampler _sampler;
    private bool _disposed;

    public VkHdriTexture(VkContext vk, int width, int height, float[] rgb)
    {
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
            throw new ArgumentOutOfRangeException(nameof(width),
                $"HDRI resolution {width}x{height} is outside the supported range (1..{MaxDimension}).");
        if (rgb.Length != width * height * 3)
            throw new ArgumentException("rgb array length does not match width*height*3.", nameof(rgb));

        _vk = vk;
        Width = width;
        Height = height;
        var api = vk.Api;
        var device = vk.Device;

        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R16G16B16A16Sfloat,
            Extent = new Extent3D((uint)width, (uint)height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        api.CreateImage(device, in imageInfo, null, out _image).ThrowOnError();

        api.GetImageMemoryRequirements(device, _image, out var memReq);
        var allocInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = memReq.Size,
            MemoryTypeIndex = (uint)VkMemoryHelper.FindSuitableMemoryTypeIndex(
                api, vk.PhysicalDevice, memReq.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        api.AllocateMemory(device, in allocInfo, null, out _memory).ThrowOnError();
        api.BindImageMemory(device, _image, _memory, 0).ThrowOnError();

        UploadRgbaHalf(ToRgbaHalf(rgb, width, height));

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _image,
            ViewType = ImageViewType.Type2D,
            Format = Format.R16G16B16A16Sfloat,
            Components = new ComponentMapping(ComponentSwizzle.Identity, ComponentSwizzle.Identity,
                ComponentSwizzle.Identity, ComponentSwizzle.One),
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
        };
        api.CreateImageView(device, in viewInfo, null, out _view).ThrowOnError();

        var samplerInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Linear,
            MinFilter = Filter.Linear,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = SamplerAddressMode.Repeat,      // azimuth wraps at the date line
            AddressModeV = SamplerAddressMode.ClampToEdge, // poles are the image's own top/bottom row, not a wrap seam
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MinLod = 0,
            MaxLod = 0
        };
        api.CreateSampler(device, in samplerInfo, null, out _sampler).ThrowOnError();
    }

    private static Half[] ToRgbaHalf(float[] rgb, int width, int height)
    {
        var data = new Half[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            data[i * 4 + 0] = (Half)rgb[i * 3 + 0];
            data[i * 4 + 1] = (Half)rgb[i * 3 + 1];
            data[i * 4 + 2] = (Half)rgb[i * 3 + 2];
            data[i * 4 + 3] = (Half)1.0f;
        }
        return data;
    }

    private void UploadRgbaHalf(Half[] data)
    {
        var api = _vk.Api;
        var device = _vk.Device;
        ulong size = (ulong)(data.Length * sizeof(ushort));

        var stagingInfo = new BufferCreateInfo
        {
            SType = StructureType.BufferCreateInfo,
            Size = size,
            Usage = BufferUsageFlags.TransferSrcBit,
            SharingMode = SharingMode.Exclusive
        };
        api.CreateBuffer(device, in stagingInfo, null, out var stagingBuffer).ThrowOnError();
        api.GetBufferMemoryRequirements(device, stagingBuffer, out var stagingReq);
        var stagingAlloc = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = stagingReq.Size,
            MemoryTypeIndex = (uint)VkMemoryHelper.FindSuitableMemoryTypeIndex(api, _vk.PhysicalDevice,
                stagingReq.MemoryTypeBits, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit)
        };
        api.AllocateMemory(device, in stagingAlloc, null, out var stagingMemory).ThrowOnError();
        api.BindBufferMemory(device, stagingBuffer, stagingMemory, 0).ThrowOnError();

        void* mapped = null;
        api.MapMemory(device, stagingMemory, 0, size, 0, ref mapped).ThrowOnError();
        fixed (Half* src = data)
            new ReadOnlySpan<byte>((byte*)src, (int)size).CopyTo(new Span<byte>(mapped, (int)size));
        api.UnmapMemory(device, stagingMemory);

        try
        {
            var cmd = _vk.Pool.CreateCommandBuffer("VkHdriTexture");
            cmd.BeginRecording();

            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            Transition(cmd.InternalHandle, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, range,
                AccessFlags.None, AccessFlags.TransferWriteBit);

            var region = new BufferImageCopy
            {
                BufferOffset = 0,
                BufferRowLength = 0,
                BufferImageHeight = 0,
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageOffset = new Offset3D(0, 0, 0),
                ImageExtent = new Extent3D((uint)Width, (uint)Height, 1)
            };
            api.CmdCopyBufferToImage(cmd.InternalHandle, stagingBuffer, _image, ImageLayout.TransferDstOptimal, 1, in region);

            Transition(cmd.InternalHandle, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal, range,
                AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit);

            cmd.SubmitAndWait();
        }
        finally
        {
            api.DestroyBuffer(device, stagingBuffer, null);
            api.FreeMemory(device, stagingMemory, null);
        }
    }

    private void Transition(CommandBuffer cmd, ImageLayout from, ImageLayout to, ImageSubresourceRange range,
        AccessFlags srcAccess, AccessFlags dstAccess)
    {
        var barrier = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = from,
            NewLayout = to,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = _image,
            SubresourceRange = range,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess
        };
        _vk.Api.CmdPipelineBarrier(cmd, PipelineStageFlags.AllCommandsBit, PipelineStageFlags.AllCommandsBit,
            0, 0, null, 0, null, 1, in barrier);
    }

    public DescriptorImageInfo DescriptorImageInfo => new()
    {
        ImageLayout = ImageLayout.ShaderReadOnlyOptimal,
        ImageView = _view,
        Sampler = _sampler
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var api = _vk.Api;
        var device = _vk.Device;
        api.DestroySampler(device, _sampler, null);
        api.DestroyImageView(device, _view, null);
        api.DestroyImage(device, _image, null);
        api.FreeMemory(device, _memory, null);
    }
}
