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

using LibreMetaverse;
using Material.Icons;

namespace Radegast.Veles.Core;

/// <summary>
/// Single source of truth for WearableType icons, replacing three previously separate and
/// inconsistent emoji switches (AppearanceViewModel, WearableViewModel, OutfitEditViewModel).
/// MDI's fashion coverage is thin, so a few types fall back to the same generic Hanger icon -
/// Hanger/CoatHanger/ClothesHanger are aliases for one identical path, confirmed via the
/// restored Material.Icons.dll's MaterialIconDataProvider, not three distinct icons.
/// </summary>
public static class WearableTypeIcons
{
    public static MaterialIconKind Resolve(WearableType type) => type switch
    {
        WearableType.Shape      => MaterialIconKind.Human,
        WearableType.Skin       => MaterialIconKind.FaceManOutline,
        WearableType.Hair       => MaterialIconKind.ContentCut,
        WearableType.Eyes       => MaterialIconKind.Eye,
        WearableType.Shirt      => MaterialIconKind.TshirtCrew,
        WearableType.Pants      => MaterialIconKind.Hanger,
        WearableType.Shoes      => MaterialIconKind.ShoeSneaker,
        WearableType.Socks      => MaterialIconKind.ShoePrint,
        WearableType.Jacket     => MaterialIconKind.Hanger,
        WearableType.Gloves     => MaterialIconKind.Glove,
        WearableType.Undershirt => MaterialIconKind.TshirtVOutline,
        WearableType.Underpants => MaterialIconKind.Underwear,
        WearableType.Skirt      => MaterialIconKind.Hanger,
        WearableType.Alpha      => MaterialIconKind.EyeOff,
        WearableType.Tattoo     => MaterialIconKind.Palette,
        WearableType.Physics    => MaterialIconKind.Cog,
        WearableType.Universal  => MaterialIconKind.Sparkles,
        _                       => MaterialIconKind.Hanger,
    };
}
