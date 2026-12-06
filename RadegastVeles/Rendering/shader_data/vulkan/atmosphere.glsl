// Vulkan variant of ../atmosphere.glsl. See plan Section 7 -- same #define-aliasing
// approach as vulkan/shadow.glsl: every function body below is byte-identical to the GL
// original, only the uniform declarations changed (folded into the including shader's
// PerFrame UBO, since atmosphere params are per-frame data like lighting/shadow state).
//
// NOTE: do not put a #version directive in this file -- textually inlined below the
// including shader's own #version line, same as the GL original.

#define uBlueHorizon   frame.uBlueHorizon
#define uBlueDensity   frame.uBlueDensity
#define uHazeHorizon   frame.uHazeHorizon
#define uHazeDensity   frame.uHazeDensity
#define uSunlightColor frame.uSunlightColor
#define uAmbient       frame.uAmbient
#define uSunDirection  frame.uSunDirection
#define uSunGlowFocus  frame.uSunGlowFocus
#define uSunGlowSize   frame.uSunGlowSize
#define uHdriEnabled   frame.uHdriEnabled
#define uHdriExposure  frame.uHdriExposure
#define uHdriRotation  frame.uHdriRotation

// HDRI Local Preview: an equirectangular image loaded from disk, substituted for the procedural
// WindLight sky everywhere atmSkyGradient()/atmHazeColor() are sampled (sky dome, water
// reflection/haze, prim/terrain fog) -- see VkDescriptorSetLayouts.CreatePerFrameLayout's own
// note on why this binding lives on the SHARED set 0 rather than any one pipeline's set 1: every
// shader that includes this file already binds that same set, so one texture/one set of
// controls serves all of them with no duplicated wiring.
layout(set = 0, binding = 1) uniform sampler2D uHdriTex;

// Equirectangular lookup: azimuth (rotated by uHdriRotation) maps to U via atan2, elevation to V
// via acos. Assumes the image's top row is the zenith (dir.z=+1) and bottom row the nadir --
// the overwhelmingly common convention for downloadable equirect HDRIs (Poly Haven etc.), the
// same assumption upstream's own HDRI Local Preview makes.
vec3 atmSampleHdri(vec3 dir)
{
    float cs = cos(uHdriRotation), sn = sin(uHdriRotation);
    vec2  xy = vec2(dir.x * cs - dir.y * sn, dir.x * sn + dir.y * cs);
    float u  = atan(xy.y, xy.x) * (1.0 / 6.28318530718) + 0.5;
    float v  = acos(clamp(dir.z, -1.0, 1.0)) * (1.0 / 3.14159265359);
    return texture(uHdriTex, vec2(u, v)).rgb * uHdriExposure;
}

// Combined atmosphere illumination. WL regions split sky brightness
// unpredictably between sunlight and ambient — live EEP data has shown
// ambient-dominant skies whose sun_moon_color is nearly dark. LL's own
// atmospherics shade the sky as blue_horizon * (sunlight + ambient), so every
// gradient tint below is modulated by this combined term; a formula leaning
// only on uSunlightColor renders such regions as a flat unlit blue_horizon.
vec3 atmLight()
{
    return uSunlightColor * 0.70 + uAmbient * 0.65;
}

// Soft highlight shoulder: linear below 0.8, asymptotic toward 1.0 above.
// Region presets legitimately push tints past 1.0 (dawn magentas, ambient > 1);
// letting GL hard-clip them flattens the sky into a neon poster, while this
// compresses the overshoot and preserves the hue gradient.
vec3 atmSoftClip(vec3 c)
{
    vec3 x = max(c - vec3(0.8), vec3(0.0));
    return min(c, vec3(0.8)) + x / (1.0 + 5.0 * x);
}

// Colour of the haze band sitting on the horizon: the fog/aerial-perspective
// target for terrain, prims and near-horizon water. Deliberately has no view
// or sun-direction dependence so geometry fog stays cheap and view-consistent;
// atmSkyGradient() layers the directional sun tint on top of this.
vec3 atmHazeColor()
{
    if (uHdriEnabled != 0)
    {
        // No real direction at this call site (haze/fog is direction-independent by design --
        // see this function's own header comment) -- a near-horizon sample in the sun's
        // azimuth-agnostic forward direction is the closest equivalent "horizon colour" the
        // HDRI has to offer, so geometry fog fades toward something that actually matches the
        // loaded sky instead of a stale procedural tint.
        return atmSampleHdri(vec3(1.0, 0.0, 0.0));
    }

    // Denser/brighter haze pushes the horizon from tinted sky-blue toward a
    // bright desaturated white; both ends are lit by the combined illumination.
    float hazeStrength = clamp(uHazeHorizon * 1.7 + uHazeDensity * 0.25, 0.0, 1.0);
    vec3  tint = mix(uBlueHorizon * vec3(1.50, 1.45, 1.30), vec3(1.10), hazeStrength);
    return atmSoftClip(tint * atmLight());
}

// Full clear-sky colour for a world-space direction: zenith→horizon gradient,
// horizon haze band, sun-side warm scatter and a two-lobe forward-scatter glow.
// No sun disc and no clouds — those belong to sky.frag only.
vec3 atmSkyGradient(vec3 dir)
{
    if (uHdriEnabled != 0) return atmSampleHdri(dir);

    float elev = clamp(dir.z, 0.0, 1.0);
    vec3  light = atmLight();

    // Three-stop gradient, every stop lit by the combined illumination.
    // blue_density deepens/darkens the zenith toward its dominant hue; the
    // per-channel factor is FLOORED at 0.28 (was 0.35 -- raised the ceiling on how deep the
    // zenith can go, since a shallower floor read as a washed-out, flat overhead sky on
    // regions with strong blue_density) so an extreme region density can only deepen the
    // zenith, never zero channels out into a flat primary.
    vec3 zenith = uBlueHorizon
                * clamp(vec3(0.95) - uBlueDensity * vec3(1.10, 0.55, 0.15),
                        vec3(0.28), vec3(1.0))
                * light;
    vec3 midSky  = uBlueHorizon * 1.28 * light;
    vec3 horizon = atmHazeColor();

    vec3 upper = mix(midSky, zenith, smoothstep(0.10, 0.65, elev));

    // Horizon band width grows with haze density.
    float band = mix(9.0, 4.0, clamp(uHazeDensity * 0.5, 0.0, 1.0));
    float hw   = exp(-elev * band);
    vec3  sky  = mix(upper, horizon, hw);

    // Warm in-scatter near the horizon on the sun side of the sky.
    float cosA   = dot(dir, uSunDirection);
    float sunAmt = pow(clamp(cosA * 0.5 + 0.5, 0.0, 1.0), 4.0);
    sky += uSunlightColor * (uHazeHorizon * 0.9) * hw * sunAmt;

    // Two-lobe forward-scatter glow: a tight WL-driven corona plus a broad,
    // subtle brightening of the whole sun-side sky. Clamped like the old sky
    // shader so odd region glow values can't wash out the frame.
    float glowExp   = clamp(uSunGlowFocus * 16.0 + 8.0, 4.0, 24.0);
    float glowTight = pow(max(cosA, 0.0), glowExp) * clamp(uSunGlowSize, 0.0, 3.0) * 0.25;
    float glowWide  = pow(max(cosA, 0.0), 3.0) * 0.10;
    sky += uSunlightColor * (glowTight + glowWide);

    return atmSoftClip(sky);
}
