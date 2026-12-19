//!HOOK MAIN
//!BIND HOOKED
//!DESC LocalPlayer-Sharpen

// Work on video before scaling and subtitle composition. Keep the selected
// mpv scaler, suppress flat-area noise and limit overshoot on hard edges.
vec4 hook() {
    vec4 center = HOOKED_tex(HOOKED_pos);
    vec3 left = HOOKED_texOff(vec2(-1.0, 0.0)).rgb;
    vec3 right = HOOKED_texOff(vec2(1.0, 0.0)).rgb;
    vec3 up = HOOKED_texOff(vec2(0.0, -1.0)).rgb;
    vec3 down = HOOKED_texOff(vec2(0.0, 1.0)).rgb;
    vec3 diff = center.rgb - 0.25 * (left + right + up + down);
    float edge = dot(diff, vec3(0.2126, 0.7152, 0.0722));
    float detail = clamp(edge * 0.32, -0.038, 0.038) * smoothstep(0.004, 0.025, abs(edge));
    return vec4(clamp(center.rgb + detail, 0.0, 1.0), center.a);
}
