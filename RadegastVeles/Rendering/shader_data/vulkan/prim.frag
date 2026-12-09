#version 310 es
precision mediump float;

// Vulkan variant of ../prim.frag. Only the declaration block below (through the #define
// aliases) differs from the GL original -- every function body from `vec2
// transformUv(...)` onward is byte-identical to it, so the shading/PBR/terrain-triplanar
// math itself is untouched, only how its inputs are declared. This keeps the highest-risk
// part of this file (700+ lines of precision-sensitive lighting math) out of the
// conversion's blast radius entirely.

layout(location = 3) in vec3 vNormal;
layout(location = 4) in vec3 vViewPos;
layout(location = 5) in vec2 vTexCoord;
layout(location = 7) in vec3 vObjPos;
layout(location = 8) in vec3 vObjNormal;
layout(location = 9) in vec3 vWorldPos;

layout(location = 0) flat in vec4 vInstColor;
layout(location = 1) flat in vec4 vInstMisc;
layout(location = 2) flat in int  vInstAlphaMode;
layout(location = 6) in vec4 vTangent;

layout(location = 0) out vec4 fragColor;

// Set 0: per-frame data -- see prim.vert for the full struct (shared descriptor set, must
// match exactly). #define-aliased below so the shading code can keep reading these as bare
// names, same technique vulkan/shadow.glsl and vulkan/atmosphere.glsl already use.
layout(set = 0, binding = 0) uniform PerFrame
{
    mat4 uView;
    mat4 uProj;
    mat4 uViewInv;

    vec3  uSunDir;
    vec3  uSunColor;
    vec3  uAmbientColor;
    float uFogDensity;

    vec3  uBlueHorizon;
    vec3  uBlueDensity;
    float uHazeHorizon;
    float uHazeDensity;
    vec3  uSunlightColor;
    vec3  uAmbient;
    vec3  uSunDirection;
    float uSunGlowFocus;
    float uSunGlowSize;

    int   uPointLightCount;
    vec3  uPointLightPos[4];
    vec3  uPointLightColor[4];
    float uPointLightRadius[4];
    float uPointLightFalloff[4];

    int   uShadowsOn;
    mat4  uLightVp;
    int   uPointShadowCount;
    vec3  uPointShadowPos[2];
    float uPointShadowFar[2];

    int  uHasSsao;
    vec2 uScreenSize;

    int   uHdriEnabled;
    float uHdriExposure;
    float uHdriRotation;

    // Mirror prims -- prim.frag-only (sky.frag/water.frag don't declare these trailing
    // fields since they never read them; std140 only requires offsets to agree up to what a
    // given shader actually uses). uMirrorReflViewProj is the reflected camera's view*proj,
    // computed once per frame from the single active mirror plane's position/normal (see
    // VkViewportControl's plane-reflection notes) -- v1 supports at most one live mirror.
    mat4 uMirrorReflViewProj;
    int  uHasMirrorReflection;
} frame;

#define uSunDir       frame.uSunDir
#define uSunColor     frame.uSunColor
#define uAmbientColor frame.uAmbientColor
#define uFogDensity   frame.uFogDensity
#define uHasSsao      frame.uHasSsao
#define uScreenSize   frame.uScreenSize
#define uPointLightCount  frame.uPointLightCount
#define uPointLightPos    frame.uPointLightPos
#define uPointLightColor  frame.uPointLightColor
#define uPointLightRadius frame.uPointLightRadius
#define uPointLightFalloff frame.uPointLightFalloff
#define uMirrorReflViewProj  frame.uMirrorReflViewProj
#define uHasMirrorReflection frame.uHasMirrorReflection
#define uViewInv             frame.uViewInv

// Set 1: per-pass samplers (shadow.glsl declares uShadowMap/uPointShadowMap0/1 at
// bindings 1-3 when included below; SSAO's map lives here too since it's also bound once
// per pass, not per material).
layout(set = 1, binding = 0) uniform sampler2D uSsaoMap;
// SSR (bindings 4-6): uSsrSceneColor is the shared opaque-scene snapshot (the SAME image water
// refraction samples -- see VkViewportControl.EnsureOpaqueSnapshotTarget's own doc comment).
// uSsrDepth/uSsrNormal are the G-buffer targets the SSAO pre-pass already populates every frame
// SSR (or SSAO) is active -- point-sampled (see VkViewportControl.EnsureGBufferTarget's own
// sampler comment: filtering across a depth/normal discontinuity produces nonsense).
layout(set = 1, binding = 4) uniform sampler2D uSsrSceneColor;
layout(set = 1, binding = 5) uniform sampler2D uSsrDepth;
layout(set = 1, binding = 6) uniform sampler2D uSsrNormal;
// Mirror prims' reflection pre-pass output -- rendered by VkPrimPipeline.ReflOpaque from a
// camera reflected across the active mirror plane (same technique/pipeline as water's own
// reflection pre-pass, generalized from a fixed Z-plane to an arbitrary one). Written only
// when the target is (re)created (VkPrimDescriptorSets.UpdateMirrorReflectionTex), not per
// frame -- whether it's meaningful this frame is controlled by uHasMirrorReflection above.
layout(set = 1, binding = 7) uniform sampler2D uMirrorReflectionTex;

// Baked per-PIPELINE-OBJECT at creation time, not per-draw or per-frame -- true only for
// VkPrimPipeline.Ssr (the SSR redraw variant), false (and dead-code-eliminated by the driver)
// for Opaque/Alpha/ReflOpaque. First use of a GLSL specialization constant in this codebase --
// see VkPrimPipeline.CreateSsrVariant's own doc comment for why this was chosen over a push
// constant or a second per-frame UBO write.
layout(constant_id = 0) const bool kIsSsrPass = false;
// Mirror VkViewportControl.SsrRoughnessThreshold exactly -- no shared source of truth between
// C# and GLSL for this constant, keep both in sync by hand.
const float kSsrRoughnessThreshold = 0.35;

// Set 2: per-material -- samplers as individual opaque bindings (can't live inside a
// uniform block, GL or Vulkan), everything else folded into one Material UBO at binding 5.
layout(set = 2, binding = 0) uniform sampler2D uAlbedo;
layout(set = 2, binding = 1) uniform sampler2D uNormalMap;
layout(set = 2, binding = 2) uniform sampler2D uSpecularMap;
layout(set = 2, binding = 3) uniform sampler2D uMetallicRoughnessMap;
layout(set = 2, binding = 4) uniform sampler2D uEmissiveMap;

layout(set = 2, binding = 5) uniform Material
{
    int  uHasTexture;
    int  uHasBump;
    int  uIsTerrain;

    int  uHasMaterial;
    int  uHasNormalMap;
    vec4 uNormalUvST;
    float uNormalUvRot;

    int  uHasSpecularMap;
    vec4 uSpecUvST;
    float uSpecUvRot;
    vec4 uSpecColor;
    float uSpecExp;
    float uEnvIntensity;

    int  uIsPBR;
    int  uHasMRMap;
    vec4 uMRUvST;
    float uMRUvRot;

    int  uHasEmissiveMap;
    vec4 uEmissiveUvST;
    float uEmissiveUvRot;

    vec4  uBaseColorFactor;
    float uMetallicFactor;
    float uRoughnessFactor;
    vec3  uEmissiveFactor;

    vec4 uPbrNormalUvST;
    float uPbrNormalUvRot;
    vec4 uBaseColorUvST;
    float uBaseColorUvRot;

    int uIsMirror;
} mat;

#define uHasTexture        mat.uHasTexture
#define uHasBump           mat.uHasBump
#define uIsTerrain         mat.uIsTerrain
#define uHasMaterial       mat.uHasMaterial
#define uHasNormalMap      mat.uHasNormalMap
#define uNormalUvST        mat.uNormalUvST
#define uNormalUvRot       mat.uNormalUvRot
#define uHasSpecularMap    mat.uHasSpecularMap
#define uSpecUvST          mat.uSpecUvST
#define uSpecUvRot         mat.uSpecUvRot
#define uSpecColor         mat.uSpecColor
#define uSpecExp           mat.uSpecExp
#define uEnvIntensity      mat.uEnvIntensity
#define uIsPBR             mat.uIsPBR
#define uHasMRMap          mat.uHasMRMap
#define uMRUvST            mat.uMRUvST
#define uMRUvRot           mat.uMRUvRot
#define uHasEmissiveMap    mat.uHasEmissiveMap
#define uEmissiveUvST      mat.uEmissiveUvST
#define uEmissiveUvRot     mat.uEmissiveUvRot
#define uBaseColorFactor   mat.uBaseColorFactor
#define uMetallicFactor    mat.uMetallicFactor
#define uRoughnessFactor   mat.uRoughnessFactor
#define uEmissiveFactor    mat.uEmissiveFactor
#define uPbrNormalUvST     mat.uPbrNormalUvST
#define uPbrNormalUvRot    mat.uPbrNormalUvRot
#define uBaseColorUvST     mat.uBaseColorUvST
#define uBaseColorUvRot    mat.uBaseColorUvRot
#define uIsMirror          mat.uIsMirror

const float kKey = 0.70;

// Shared atmosphere model — only atmHazeColor() is used here, as the distance-
// haze target colour. Sharing the formula with sky.frag/water.frag keeps hazed
// geometry converging on the exact colour the sky shows at the horizon.
#include "atmosphere.glsl"

// Shared shadow-mapping helpers (sampleDirShadow/samplePointShadow) — see
// shadow.glsl. Declares its own uShadowsOn/uLightVp/uShadowMap/uPointShadow*
// uniforms.
#include "shadow.glsl"

// Local point lights (SL "Light" prims) — nearest few to the camera, collected
// by SceneLightStreamer and selected per-frame by the viewport. Colour is
// already premultiplied by Intensity (see LocalLight.Color); Radius/Falloff
// drive the smooth-cutoff attenuation curve below, mirroring the LightData
// params an SL builder actually sets in the edit UI.
const int kMaxLocalLights = 4;

// Distance haze (aerial perspective). Applied to every lit and fullbright path —
// atmosphere doesn't care what it's in front of. Operates on display-space
// colour (post-tonemap/gamma), matching how the WL colour params are treated
// throughout this renderer.
vec3 applyFog(vec3 col)
{
    if (uFogDensity <= 0.0) return col;
    float f = 1.0 - exp(-length(vViewPos) * uFogDensity);
    return mix(col, atmHazeColor(), f);
}

// Fill light - cool, lower-left of camera (view space, pre-normalised)
const vec3  kFillDir   = vec3(-0.8893, -0.2540, 0.3810); // normalize(-0.7,-0.2, 0.3)
const vec3  kFillColor = vec3(0.76, 0.88, 1.00);
const float kFill      = 0.28;

// Rim / back light - behind the subject (negative view-space Z = away from camera),
// slight upward tilt. Creates silhouette-edge definition on avatars and prims.
// Pure diffuse - no specular component.
const vec3  kRimDir    = vec3(0.0, 0.0995, -0.9950);    // normalize(0, 0.1, -1)
const vec3  kRimColor  = vec3(0.82, 0.88, 1.00);
const float kRim       = 0.18;
const float PI         = 3.14159265359;

// ACES filmic tone-mapping approximation (Narkowicz 2015).
// Maps HDR linear colour to [0,1] before gamma correction, preventing hard
// clipping on bright specular highlights. Used by the SL deferred renderer.
vec3 acesFilmic(vec3 x)
{
    const float a = 2.51;
    const float b = 0.03;
    const float c = 2.43;
    const float d = 0.59;
    const float e = 0.14;
    return clamp((x * (a * x + b)) / (x * (c * x + d) + e), 0.0, 1.0);
}

vec2 transformUv(vec2 uv, vec4 st, float rot)
{
    vec2 scaled = (uv - 0.5) * st.xy + 0.5;
    float c = cos(rot);
    float s = sin(rot);
    vec2 centered = scaled - 0.5;
    vec2 rotated = vec2(centered.x * c - centered.y * s,
                        centered.x * s + centered.y * c);
    return rotated + 0.5 + st.zw;
}

// ── Terrain triplanar path ────────────────────────────────────────────────────
// Fixes severe texture stretching on steep terrain: SculptMesh's UVs (vTexCoord) are a
// simple top-down (x,y)-grid projection with no dependence on height, so a near-vertical
// slope has many vertices sharing nearly the same UV — the old single pre-baked splat
// texture got smeared across the whole vertical extent. Sampling from world/object-space
// position along three axes and blending by how much the surface normal faces each axis
// sidesteps that entirely: steep faces draw mostly from the side projections, which don't
// stretch, while flat ground keeps using (effectively) the old top-down look.

vec3 triplanarSample(sampler2D tex, vec3 p, vec3 blend)
{
    vec3 cx = texture(tex, p.yz).rgb;
    vec3 cy = texture(tex, p.xz).rgb;
    vec3 cz = texture(tex, p.xy).rgb;
    return cx * blend.x + cy * blend.y + cz * blend.z;
}

vec3 terrainAlbedo()
{
    // Layer-select map (baked by TerrainSplat.BuildLayersAsync), sampled at the mesh's
    // existing UV — bilinear-filtered by the GPU, giving the same cross-cell smoothing
    // the old CPU composite achieved by hand-blending neighbouring heightmap cells.
    float layer = texture(uEmissiveMap, vTexCoord).r * 3.0;

    vec3 n = normalize(vObjNormal);
    vec3 blend = pow(abs(n), vec3(4.0));
    blend /= (blend.x + blend.y + blend.z + 1e-5);

    // ~32 m per detail-tile repeat, matching the tiling density the old CPU splat used
    // (256-texel detail tiles repeating 8× across the 256 m region).
    const float kTileScale = 1.0 / 32.0;
    vec3 p = vObjPos * kTileScale;

    // Anti-tiling: a very-low-frequency (~260 m repeat) pass over the first detail
    // texture drives a subtle domain warp of the sample position plus a macro
    // brightness modulation below. Either alone still shows the 32 m repeat grid
    // at middle distance; together the repetition stops being findable. Warp
    // amplitude is deliberately small — at 0.35 it produced obvious marbled
    // swirls across the whole ground.
    vec3 vary = triplanarSample(uAlbedo, p * 0.123, blend);
    p += (vary - 0.5) * 0.10;

    vec3 c0 = triplanarSample(uAlbedo,              p, blend);
    vec3 c1 = triplanarSample(uNormalMap,            p, blend);
    vec3 c2 = triplanarSample(uSpecularMap,          p, blend);
    vec3 c3 = triplanarSample(uMetallicRoughnessMap, p, blend);

    // Smooth "tent" weight per layer index — always all four samples (branch-free, GPU-
    // friendly, cheap next to a single terrain draw call), naturally reducing to a
    // two-layer blend since at most two tents overlap at any given layer value.
    float w0 = clamp(1.0 - abs(layer - 0.0), 0.0, 1.0);
    float w1 = clamp(1.0 - abs(layer - 1.0), 0.0, 1.0);
    float w2 = clamp(1.0 - abs(layer - 2.0), 0.0, 1.0);
    float w3 = clamp(1.0 - abs(layer - 3.0), 0.0, 1.0);
    float wSum = w0 + w1 + w2 + w3;
    vec3 albedo = (c0 * w0 + c1 * w1 + c2 * w2 + c3 * w3) / max(wSum, 0.0001);

    // Macro variation: large-scale brightness undulation (second half of the
    // anti-tiling scheme above) — reads as natural ground patchiness.
    return albedo * (0.90 + 0.20 * vary.r);
}

// ── PBR helpers (GGX / Cook-Torrance) ────────────────────────────────────────

float distributionGGX(float NdotH, float roughness)
{
    float a  = roughness * roughness;
    float a2 = a * a;
    float d  = NdotH * NdotH * (a2 - 1.0) + 1.0;
    return a2 / (PI * d * d + 1e-7);
}

float geometrySchlickGGX(float NdotV, float roughness)
{
    float r = roughness + 1.0;
    float k = (r * r) / 8.0;
    return NdotV / (NdotV * (1.0 - k) + k);
}

float geometrySmith(float NdotV, float NdotL, float roughness)
{
    return geometrySchlickGGX(NdotV, roughness) * geometrySchlickGGX(NdotL, roughness);
}

vec3 fresnelSchlick(float cosTheta, vec3 F0)
{
    return F0 + (1.0 - F0) * pow(clamp(1.0 - cosTheta, 0.0, 1.0), 5.0);
}

// Local point lights, Cook-Torrance (mirrors the sun's key-light block in
// pbrLighting below, just summed over up to kMaxLocalLights local sources).
vec3 pointLightsPBR(vec3 albedo, float metallic, float roughness, vec3 F0,
                     vec3 n, vec3 v, float NdotV)
{
    vec3 Lo = vec3(0.0);
    for (int i = 0; i < kMaxLocalLights; i++)
    {
        if (i >= uPointLightCount) break;

        vec3  toLight = uPointLightPos[i] - vWorldPos;
        float dist    = length(toLight);
        vec3  L       = toLight / max(dist, 0.001);

        // Smooth-cutoff falloff driven by the light's own Radius/Falloff (from
        // Primitive.LightData): 1 at the source, 0 at Radius, curve shaped by
        // Falloff. Squaring softens the cutoff so it doesn't read as a hard edge.
        float atten = clamp(1.0 - pow(dist / max(uPointLightRadius[i], 0.001),
                                       max(uPointLightFalloff[i], 0.001)), 0.0, 1.0);
        atten *= atten;
        if (atten <= 0.0) continue;

        float shadow = samplePointShadow(i, vWorldPos, n);
        vec3  radiance = uPointLightColor[i] * atten * shadow;

        vec3  H     = normalize(L + v);
        float NdotL = max(dot(n, L), 0.0);
        float NdotH = max(dot(n, H), 0.0);
        float HdotV = max(dot(H, v), 0.0);

        float D = distributionGGX(NdotH, roughness);
        float G = geometrySmith(NdotV, NdotL, roughness);
        vec3  F = fresnelSchlick(HdotV, F0);

        vec3 specular = (D * G * F) / (4.0 * NdotV * NdotL + 0.001);
        vec3 kD = (vec3(1.0) - F) * (1.0 - metallic);

        Lo += (kD * albedo / PI + specular) * radiance * NdotL;
    }
    return Lo;
}

// ── PBR lighting path ────────────────────────────────────────────────────────

// Reconstruct view-space position from a uSsrDepth sample -- copied verbatim from ssao.frag's
// own viewPosFromDepth (same Vulkan-native-[0,1]-NDC-z reasoning; frame.uProj is already bound
// at set 0 here, so no new uniform is needed to duplicate this).
vec3 viewPosFromDepth(vec2 uv, float depth)
{
    float ndcZ = depth;
    float ndcX = uv.x * 2.0 - 1.0;
    float ndcY = uv.y * 2.0 - 1.0;
    float projA = frame.uProj[2][2];
    float projB = frame.uProj[3][2];
    float viewZ = -projB / (ndcZ + projA);
    float viewX = -viewZ * ndcX / frame.uProj[0][0];
    float viewY = -viewZ * ndcY / frame.uProj[1][1];
    return vec3(viewX, viewY, viewZ);
}

// Linear view-space ray march against the pre-shaded opaque scene's own G-buffer depth,
// producing a screen-space UV to sample uSsrSceneColor at, or a zero-confidence miss. Single
// sharp sample, no roughness blur/multi-tap -- a mirror-ish reflection only, same posture as
// water's own single-sample reflection FBO. Explicitly out of scope for v1 to blur this by
// roughness (see this session's plan risk notes).
//
// Marches in VIEW space (not screen space) so step size is a real physical distance, independent
// of perspective foreshortening -- reprojecting to screen UV only at each step's END, mirroring
// how ssao.frag's own sample loop projects view-space sample positions to UV per-iteration
// rather than marching in UV space directly. Camera is at the origin looking down -Z (confirmed
// by viewPosFromDepth's own sign convention above) -- visible geometry has NEGATIVE view-space
// z, so a productive ray continues in that same direction.
vec4 ssrTrace(vec3 viewPos, vec3 viewNormal)
{
    vec3 viewDir = normalize(viewPos);
    vec3 rayDir  = reflect(viewDir, viewNormal);
    // Reflecting back toward/behind the camera's own side -- never a valid forward march
    // target (a genuine miss, not a fixup case the way water.frag's own reflDir.z abs() dodge
    // is for its very different planar-reflection setup).
    if (rayDir.z >= 0.0) return vec4(0.0);

    const int   kSteps     = 24;
    const float kStepSize  = 0.35;  // metres per step in view space
    const float kThickness = 0.25;  // metres -- how far behind the sampled depth still counts as a hit
    const float kMaxDist   = float(kSteps) * kStepSize;

    vec3 rayPos = viewPos + viewNormal * 0.02; // small self-intersection bias along the normal
    for (int i = 0; i < kSteps; i++)
    {
        rayPos += rayDir * kStepSize;

        vec4 clip = frame.uProj * vec4(rayPos, 1.0);
        if (clip.w <= 0.0001) break;
        vec2 ndc = clip.xy / clip.w;
        if (abs(ndc.x) > 1.0 || abs(ndc.y) > 1.0) break; // marched off-screen
        vec2 uv = ndc * 0.5 + 0.5;

        float sampledDepth = texture(uSsrDepth, uv).r;
        if (sampledDepth >= 0.9999) continue; // background -- nothing to hit here, keep marching
        vec3 sampledViewPos = viewPosFromDepth(uv, sampledDepth);

        // Hit test: the marched ray point is BEHIND the sampled surface (deeper, i.e. more
        // negative view-space z) by less than kThickness -- it passed through the surface
        // between this step and the last. Same sign convention ssao.frag's own occlusion test
        // already uses (camera looks down -Z, so "closer to camera" = larger/less-negative z).
        float depthDelta = sampledViewPos.z - rayPos.z;
        if (depthDelta > 0.0 && depthDelta < kThickness)
        {
            // Screen-edge fade (avoid a hard-edged cutoff near the viewport border) and
            // march-distance fade (avoid a hard pop at kMaxDist) both feed the returned alpha as
            // a confidence/strength term, mirroring how sampleDirShadow falls back smoothly
            // rather than a hard cutoff.
            float edgeFade = smoothstep(0.0, 0.08, min(uv.x, 1.0 - uv.x))
                            * smoothstep(0.0, 0.08, min(uv.y, 1.0 - uv.y));
            float distFade = 1.0 - smoothstep(kMaxDist * 0.7, kMaxDist, length(rayPos - viewPos));
            return vec4(texture(uSsrSceneColor, uv).rgb, edgeFade * distFade);
        }
    }
    return vec4(0.0); // miss -- alpha 0, caller falls back to the existing flat ambient term untouched
}

void pbrLighting(vec3 albedo, float metallic, float roughness, float occlusion,
                 vec3 emissive, vec3 n, vec3 nGeo, vec3 v, float alpha, out vec4 result)
{
    vec3 F0 = mix(vec3(0.04), albedo, metallic);
    roughness = max(roughness, 0.04); // avoid div-by-zero

    float NdotV = max(dot(n, v), 0.001);

    vec3 Lo = vec3(0.0);
    float sunShadow = 1.0;

    // Key light (sun)
    {
        vec3  L     = uSunDir;
        vec3  H     = normalize(L + v);
        float NdotL = max(dot(n, L), 0.0);
        float NdotH = max(dot(n, H), 0.0);
        float HdotV = max(dot(H, v), 0.0);

        float D = distributionGGX(NdotH, roughness);
        float G = geometrySmith(NdotV, NdotL, roughness);
        vec3  F = fresnelSchlick(HdotV, F0);

        vec3 specular = (D * G * F) / (4.0 * NdotV * NdotL + 0.001);
        vec3 kD = (vec3(1.0) - F) * (1.0 - metallic);

        // Shadow attenuates the direct/key term fully, and (below, applied to
        // `ambient`) dims indirect light partially — see the matching comment on
        // ambientShadow in the legacy Blinn-Phong path for why pure sun-only
        // attenuation isn't enough to read as a visible shadow in every environment.
        //
        // Tested against nGeo (the smooth, un-normal-mapped normal), not the shading
        // `n` above: the shadow depth map was rendered from gl_Position alone, with no
        // normal map applied, so nGeo is what actually matches its geometry. Using the
        // normal-mapped `n` here would feed a texture-driven per-texel wobble into both
        // the offset direction/magnitude and NdotL's implicit gating — the same class of
        // bug already found and fixed once for terrain's bump map (see shadow.glsl's
        // normal-offset-bias comment); normal maps reintroduce it for any other surface.
        float geoNdotL = max(dot(nGeo, L), 0.0);
        sunShadow = sampleDirShadow(vWorldPos, nGeo, geoNdotL);

        Lo += (kD * albedo / PI + specular) * uSunColor * kKey * NdotL * sunShadow;
    }

    // Local point lights (SL "Light" prims).
    Lo += pointLightsPBR(albedo, metallic, roughness, F0, n, v, NdotV);

    // Fill light
    {
        vec3  L     = kFillDir;
        vec3  H     = normalize(L + v);
        float NdotL = max(dot(n, L), 0.0);
        float NdotH = max(dot(n, H), 0.0);
        float HdotV = max(dot(H, v), 0.0);

        float D = distributionGGX(NdotH, roughness);
        float G = geometrySmith(NdotV, NdotL, roughness);
        vec3  F = fresnelSchlick(HdotV, F0);

        vec3 specular = (D * G * F) / (4.0 * NdotV * NdotL + 0.001);
        vec3 kD = (vec3(1.0) - F) * (1.0 - metallic);

        Lo += (kD * albedo / PI + specular) * kFillColor * kFill * NdotL;
    }

    // Rim light: pure diffuse, no specular. Illuminates silhouette edges by
    // lighting surfaces that face away from the camera (negative view-space Z normal).
    {
        float NdotL = max(dot(n, kRimDir), 0.0);
        Lo += (1.0 - metallic) * albedo / PI * kRimColor * kRim * NdotL;
    }

    // Indirect ambient: split into diffuse and specular terms, each sampled from the sky
    // (or the loaded HDRI, when enabled) in the relevant direction via atmSkyGradient() --
    // the same function the sky dome/fog already use (atmosphere.glsl). Reflection Probes
    // v1 (#3): a cheap single-sample-per-lobe stand-in for the SL PBR viewer's own
    // cubemap-captured/convolved irradiance+radiance maps (reflectionProbeF.glsl/pbrIbl
    // upstream) -- no capture pass, no mip chain, no per-object probes; every PBR face just
    // reads the literal sky colour in the normal/reflection direction instead. Mirrors
    // pbrIbl's own `diffuse = irradiance * diffuseColor; specular = radiance *
    // (specularColor*brdf.x+brdf.y)` shape, with specScale standing in for the real
    // split-sum BRDF LUT term -- and, unlike upstream, fully replaces the old flat
    // uAmbientColor term rather than supplementing it (upstream's own PBR path has no such
    // flat term once probes exist either).
    //
    // n/v are VIEW-space here (see their own declaration comments in main()), but
    // atmSkyGradient()'s direction convention is WORLD-space (dir.z = elevation assumes
    // world "up", matching uSunDirection in atmosphere.glsl, not uSunDir's view-space
    // convention above) -- mat3(uViewInv), not the full matrix, since only the rotation
    // applies to a direction.
    float ssao = (uHasSsao != 0)
        ? texture(uSsaoMap, gl_FragCoord.xy / uScreenSize).r
        : 1.0;
    vec3  F_amb      = fresnelSchlick(NdotV, F0);
    vec3  kD_amb     = (vec3(1.0) - F_amb) * (1.0 - metallic);
    // Specular ambient response: smooth surfaces reflect more of the environment.
    float specScale  = mix(0.04, 0.50, 1.0 - roughness * roughness);
    float ambientShadow = mix(0.35, 1.0, sunShadow);
    vec3  nWorld     = normalize(mat3(uViewInv) * n);
    vec3  rWorld     = normalize(mat3(uViewInv) * reflect(-v, n));
    vec3  irradiance = atmSkyGradient(nWorld);
    vec3  radiance   = atmSkyGradient(rWorld);
    vec3 ambient     = (kD_amb * albedo * irradiance + F_amb * specScale * radiance) * occlusion * ssao * ambientShadow;

    // SSR: augments, never hard-replaces, the flat ambient term above -- gated by kIsSsrPass
    // (dead-code-eliminated to nothing on Opaque/Alpha/ReflOpaque) and the same roughness
    // threshold the CPU-side candidate filter already used to decide whether this face got
    // redrawn through the SSR pass at all (this check is a safety net, not redundant busywork --
    // see FilterSsrCandidates' own comment on why both sides read the same threshold). `n` here
    // is the PERTURBED shading normal (post normal-map), not nGeo, so the reflection lines up
    // with the sharp specular highlight computed against the same normal just above.
    if (kIsSsrPass && roughness < kSsrRoughnessThreshold)
    {
        vec4 ssr = ssrTrace(vViewPos, n);
        ambient = mix(ambient, ssr.rgb * F_amb * (specScale * 2.0), ssr.a);
    }

    vec3 col = ambient + Lo + emissive;

    // ACES filmic tonemap: compresses HDR highlights to [0,1] before gamma,
    // preventing hard clipping on smooth metallic specular spikes.
    col = acesFilmic(col);
    col = pow(max(col, vec3(0.0)), vec3(1.0 / 2.2));

    result = vec4(col, alpha);
}

// Local point lights, legacy Lambert + Blinn-Phong (mirrors the sun key-light
// term in main() below). Returns a fully-weighted colour (albedo/specTint
// already applied) ready to add directly into `col`.
vec3 pointLightsLegacy(vec3 albedo, vec3 n, vec3 v, vec3 specTint, float shininess)
{
    vec3 result = vec3(0.0);
    for (int i = 0; i < kMaxLocalLights; i++)
    {
        if (i >= uPointLightCount) break;

        vec3  toLight = uPointLightPos[i] - vWorldPos;
        float dist    = length(toLight);
        vec3  L       = toLight / max(dist, 0.001);

        float atten = clamp(1.0 - pow(dist / max(uPointLightRadius[i], 0.001),
                                       max(uPointLightFalloff[i], 0.001)), 0.0, 1.0);
        atten *= atten;
        if (atten <= 0.0) continue;

        float shadow  = samplePointShadow(i, vWorldPos, n);
        vec3  contrib = uPointLightColor[i] * atten * shadow;

        float diff = max(dot(n, L), 0.0);
        vec3  h    = normalize(L + v);
        float spec = pow(max(dot(n, h), 0.0), shininess);

        result += albedo * contrib * diff + specTint * contrib * spec;
    }
    return result;
}

void main()
{
    // ── Mirror surface: bypass all normal texture/lighting and show the mirror
    // reflection pre-pass's render directly -- a clean, unlit reflection, matching a real
    // mirror's physical behaviour (and avoiding double-fogging what the pre-pass's own
    // atmosphere/fog already baked in from the reflected camera's point of view). ─────────
    if (uIsMirror != 0 && uHasMirrorReflection != 0)
    {
        vec4 clip = uMirrorReflViewProj * vec4(vWorldPos, 1.0);
        vec2 uv = clamp(clip.xy / max(clip.w, 1e-5) * 0.5 + 0.5, 0.0, 1.0);
        fragColor = vec4(texture(uMirrorReflectionTex, uv).rgb, 1.0);
        return;
    }

    // Unpack per-face / per-instance data from varyings written by prim.vert.
    vec4  faceColor    = vInstColor;
    bool  fullbright   = vInstMisc.x > 0.5;
    float glow         = vInstMisc.y;
    float shiny        = vInstMisc.z;
    float alphaCutoff  = vInstMisc.w;
    int   alphaMode    = vInstAlphaMode;

    // ── PBR path ─────────────────────────────────────────────────────────
    if (uIsPBR != 0)
    {
        vec2 bcUv = transformUv(vTexCoord, uBaseColorUvST, uBaseColorUvRot);
        vec4 base = (uHasTexture != 0)
            ? texture(uAlbedo, bcUv) * uBaseColorFactor
            : uBaseColorFactor;

        // AlphaMode 0 (None/opaque): never discard — baked textures store compositing
        // data in alpha, not GL transparency.  Mode 1 (blend) and 2 (mask) use the
        // texture alpha; for everything else keep a near-zero sentinel for degenerate
        // fully-transparent fragments produced by bad content.
        if (alphaMode != 0)
        {
            float cutoff = (alphaMode == 2) ? alphaCutoff : 0.004;
            if (base.a < cutoff) discard;
        }

        if (fullbright)
        {
            // Unclamped: a glowing face may exceed 1.0 so the bloom pass picks it up. UNORM targets
        // (Low tier, water reflection) clamp on write.
        vec3 glowCol = base.rgb * (1.0 + glow);
            fragColor = vec4(applyFog(glowCol), (alphaMode == 1) ? base.a : 1.0);
            return;
        }

        vec3 albedo = pow(base.rgb, vec3(2.2));

        vec3 n = normalize(gl_FrontFacing ? vNormal : -vNormal);
        // Smooth per-vertex normal, saved before any normal-map perturbation below —
        // this is what the shadow depth pass actually rendered with (gl_Position only,
        // no normal map involved). Used only for the shadow test (see nGeo comment on
        // the legacy Blinn-Phong path further down for the full rationale); shading
        // keeps using the perturbed `n`.
        vec3 nGeo = n;
        vec3 v = normalize(-vViewPos);

        // Per-vertex tangent basis. Fall back to screen-space derivatives only when no
        // tangent data was supplied (w == 0, e.g. placeholder meshes).
        vec3 T, B;
        bool hasTBN = abs(vTangent.w) > 0.1;
        if (hasTBN)
        {
            T = normalize(vTangent.xyz);
            B = vTangent.w * cross(n, T);
        }
        else
        {
            vec3 posDx = dFdx(vViewPos);
            vec3 posDy = dFdy(vViewPos);
            vec2 texDx = dFdx(vTexCoord);
            vec2 texDy = dFdy(vTexCoord);
            float det = texDx.x * texDy.y - texDy.x * texDx.y;
            if (abs(det) > 1e-5) {
                T = normalize( texDy.y * posDx - texDx.y * posDy);
                B = normalize(-texDy.x * posDx + texDx.x * posDy);
            } else {
                T = vec3(1.0, 0.0, 0.0);
                B = vec3(0.0, 1.0, 0.0);
            }
        }

        if (uHasNormalMap != 0 && hasTBN)
        {
            vec2 nmUv = transformUv(vTexCoord, uPbrNormalUvST, uPbrNormalUvRot);
            vec3 nmSample = texture(uNormalMap, nmUv).rgb * 2.0 - 1.0;
            n = normalize(T * nmSample.x + B * nmSample.y + n * nmSample.z);
        }

        // Sample metallic-roughness (ORM: R=occlusion, G=roughness, B=metallic)
        float metallic  = uMetallicFactor;
        float roughness = uRoughnessFactor;
        float occlusion = 1.0;
        if (uHasMRMap != 0)
        {
            vec2 mrUv = transformUv(vTexCoord, uMRUvST, uMRUvRot);
            vec4 mrSample = texture(uMetallicRoughnessMap, mrUv);
            occlusion  = mrSample.r;
            roughness *= mrSample.g;
            metallic  *= mrSample.b;
        }

        // Emissive
        vec3 emissive = uEmissiveFactor;
        if (uHasEmissiveMap != 0)
        {
            vec2 emUv = transformUv(vTexCoord, uEmissiveUvST, uEmissiveUvRot);
            emissive *= pow(texture(uEmissiveMap, emUv).rgb, vec3(2.2));
        }

        // Add glow as extra emission
        emissive += albedo * glow;

        vec4 result;
        pbrLighting(albedo, metallic, roughness, occlusion, emissive, n, nGeo, v,
                    (alphaMode == 1) ? base.a : 1.0, result);
        fragColor = vec4(applyFog(result.rgb), result.a);
        return;
    }

    // ── Legacy Blinn-Phong path ──────────────────────────────────────────
    vec4 base = (uIsTerrain != 0)
        ? vec4(terrainAlbedo(), 1.0)
        : (uHasTexture != 0)
            ? texture(uAlbedo, vTexCoord) * faceColor
            : faceColor;

    if (alphaMode != 0)
    {
        float cutoff = (alphaMode == 2) ? alphaCutoff : 0.004;
        if (base.a < cutoff) discard;
    }

    if (fullbright)
    {
        // Glow adds extra brightness on top of the fully-lit base colour,
        // approximating the emission the face would contribute to a bloom pass.
        // Unclamped: a glowing face may exceed 1.0 so the bloom pass picks it up. UNORM targets
        // (Low tier, water reflection) clamp on write.
        vec3 glowCol = base.rgb * (1.0 + glow);
        fragColor = vec4(applyFog(glowCol), (alphaMode == 1) ? base.a : 1.0);
        return;
    }

    // Linearise sRGB input for physically-plausible lighting.
    vec3 albedo = pow(base.rgb, vec3(2.2));

    vec3 n = normalize(gl_FrontFacing ? vNormal : -vNormal);
    // Smooth per-vertex normal, saved before normal-map/bump perturbation below.
    // Used only for the shadow test further down (see the sampleDirShadow call site
    // for why) — everything else keeps using the perturbed `n`.
    vec3 nGeo = n;
    vec3 v = normalize(-vViewPos);

    // Per-vertex tangent basis. Fall back to screen-space derivatives for meshes
    // without tangent data (w == 0, e.g. placeholder avatars).
    vec3 T, B;
    bool hasTBN = abs(vTangent.w) > 0.1;
    if (hasTBN)
    {
        T = normalize(vTangent.xyz);
        B = vTangent.w * cross(n, T);
    }
    else
    {
        vec3 posDx = dFdx(vViewPos);
        vec3 posDy = dFdy(vViewPos);
        vec2 texDx = dFdx(vTexCoord);
        vec2 texDy = dFdy(vTexCoord);
        float det = texDx.x * texDy.y - texDy.x * texDx.y;
        if (abs(det) > 1e-5) {
            T = normalize( texDy.y * posDx - texDx.y * posDy);
            B = normalize(-texDy.x * posDx + texDx.x * posDy);
        } else {
            T = vec3(1.0, 0.0, 0.0);
            B = vec3(0.0, 1.0, 0.0);
        }
    }

    // Material normal map: perturb normal using tangent-space sample.
    // Terrain repurposes uNormalMap/uHasNormalMap to carry a raw detail texture (not a
    // real normal map) — excluded here so it isn't misread as tangent-space normal data.
    if (uHasNormalMap != 0 && hasTBN && uIsTerrain == 0)
    {
        vec2 nmUv = transformUv(vTexCoord, uNormalUvST, uNormalUvRot);
        vec3 nmSample = texture(uNormalMap, nmUv).rgb * 2.0 - 1.0;
        n = normalize(T * nmSample.x + B * nmSample.y + n * nmSample.z);
    }
    // Legacy bump: perturb the surface normal using luminance gradient. Terrain
    // (which carries no tangent data — T/B come from the derivative fallback)
    // opts in too: the splat detail's luminance doubles as a cheap height field,
    // giving ground relief that catches the sun instead of shading dead-flat.
    else if ((uHasBump != 0 && hasTBN) || uIsTerrain != 0)
    {
        float lum  = dot(albedo, vec3(0.299, 0.587, 0.114));
        float amt  = uIsTerrain != 0 ? 0.7 : 0.5;
        n = normalize(n + (dFdx(lum) * T + dFdy(lum) * B) * amt);
    }

    // Resolve specular parameters: material path or legacy TE shiny.
    // Terrain sets HasMaterial=false (SceneTerrainBuilder) so this already reads false,
    // but the explicit uIsTerrain check guards uSpecularMap (terrain's detail2) from ever
    // being read as a real specular tint even if that ever changes.
    float specStrength;
    float shininess;
    vec3  specTint;
    if (uHasMaterial != 0 && uIsTerrain == 0)
    {
        shininess    = max(1.0, uSpecExp * 255.0);
        specStrength = 1.0;
        vec3 matSpec = uSpecColor.rgb;
        if (uHasSpecularMap != 0)
        {
            vec2 spUv = transformUv(vTexCoord, uSpecUvST, uSpecUvRot);
            matSpec *= texture(uSpecularMap, spUv).rgb;
        }
        specTint = matSpec;
    }
    else
    {
        specStrength = mix(0.06, 1.4,   shiny);
        shininess    = mix(16.0, 128.0, shiny);
        specTint     = vec3(specStrength);
    }

    // Key light (sun): standard Lambert diffuse + Blinn-Phong specular.
    // SL C++ viewer uses max(dot(N,L),0) — standard Lambert — not half-Lambert.
    // Half-Lambert (range [0.5,1.0]) washes out all shadow definition; standard
    // Lambert (range [0,1]) gives proper light/shadow contrast matching SL.
    float keyDiff = max(dot(n, uSunDir), 0.0);
    vec3  keyH    = normalize(uSunDir + v);
    float keySpec = pow(max(dot(n, keyH), 0.0), shininess);

    // Shadow only attenuates the direct/key term — fill, rim and ambient stay lit.
    //
    // Tested against nGeo, NOT the shading normal `n`: the shadow depth map was
    // rendered from gl_Position alone (no normal map, no bump), so nGeo — the
    // un-perturbed per-vertex normal — is what actually matches its geometry.
    // This matters most for terrain, which carries the strongest bump amount in
    // this shader (0.7, below) derived from a screen-space luminance derivative
    // over a triplanar/anti-tiled detail texture — an inherently noisy, per-texel
    // signal. Feeding that into sampleDirShadow's offset direction/magnitude and
    // NdotL gating (via `n`/`keyDiff`) reintroduces exactly the kind of per-texel
    // wobble the normal-offset-bias fix (see shadow.glsl) was meant to eliminate,
    // just one step removed — it shows up as shadow flicker across the terrain
    // even though the terrain's *shading* normal is allowed to be bumpy.
    float geoNdotL = max(dot(nGeo, uSunDir), 0.0);
    float sunShadow = sampleDirShadow(vWorldPos, nGeo, geoNdotL);

    // Fill light: clamped lambert, no specular
    float fillDiff = max(dot(n, kFillDir), 0.0);

    // Rim light: pure diffuse, lights silhouette edges facing away from camera.
    float rimDiff = max(dot(n, kRimDir), 0.0);

    float ssao = (uHasSsao != 0)
        ? texture(uSsaoMap, gl_FragCoord.xy / uScreenSize).r
        : 1.0;
    // Shadow also lightly dims ambient (never below 55%), on top of fully removing
    // the key/sun term above. A "pure" shadow map should only attenuate direct
    // light, but WL/EEP regions vary enormously in how much of the lighting budget
    // is ambient vs. direct sun (verified in-world: one environment had ambient
    // brighter than the sun itself, green channel exactly zero) — attenuating only
    // the sun term made shadows real but visually imperceptible whenever ambient
    // dominates. This keeps shadowed areas well short of pure black (physically
    // reasonable — real shadows still receive bounce/sky light) while making the
    // effect legible across environments instead of only in sun-dominant ones.
    float ambientShadow = mix(0.35, 1.0, sunShadow);
    vec3 col = albedo * (uAmbientColor * ssao * ambientShadow
             + uSunColor   * kKey  * keyDiff * sunShadow
             + kFillColor  * kFill * fillDiff
             + kRimColor   * kRim  * rimDiff);
    col     += uSunColor * specTint * keySpec * sunShadow;

    // Local point lights (SL "Light" prims).
    col += pointLightsLegacy(albedo, n, v, specTint, shininess);

    // Fresnel environment reflection (material path).
    if (uHasMaterial != 0 && uEnvIntensity > 0.0)
    {
        float fresnel = pow(1.0 - max(dot(n, v), 0.0), 4.0);
        col += specTint * uEnvIntensity * fresnel;
    }

    // Glow is additive self-illumination (linear space), approximating the
    // brightness that a bloom post-process would add around glowing faces.
    col += albedo * glow;

    // Convert back to sRGB for display.
    col = pow(max(col, vec3(0.0)), vec3(1.0 / 2.2));

    // Emissive alpha mode (3): alpha drives additive emission rather than
    // transparency. The final fragment is fully opaque, mirroring the SL
    // viewer's DIFFUSE_ALPHA_MODE_EMISSIVE behaviour.
    if (alphaMode == 3)
    {
        col += base.rgb * base.a;
        fragColor = vec4(applyFog(clamp(col, 0.0, 1.0)), 1.0);
        return;
    }

    fragColor = vec4(applyFog(col), (alphaMode == 1) ? base.a : 1.0);
}
