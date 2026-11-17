// 原版 Custom/KHCartoon3DV2 (特效里的卡通 3D 物件，如外道魔像) 的近似移植 (原版 Shader 源码没有，按材质参数推断) [推断]：
//   亮度 = Ramp(半兰伯特) 在 _DarkColor ~ _BrightColor 之间插值 (两色默认 0.5，再乘光色 × 强度；按原版录像的暗度取不放大)
//   边缘光 = 视线掠射处 (1 - N·V 超过 _FallOffthred 的部分，_FallOffintensity 次方收窄) × _FallOffweight × Ramp，叠加 _FlareColor
//   颜色 = 贴图 × 亮度 × 光色 × _TintColor × _NcMeshColor + 边缘光
// 光照来自特效内的方向光 (FxLight 写入全局 _FxLightDir / _FxLightColor)，没有时为相机方向的白光；不描边
Shader "KiHan/Effect/Cartoon"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _RampMap ("Ramp", 2D) = "gray" {}
        _BrightColor ("Bright Color", Color) = (0.5, 0.5, 0.5, 1)
        _DarkColor ("Dark Color", Color) = (0.5, 0.5, 0.5, 1)
        _FlareColor ("Flare Color", Color) = (1, 1, 1, 1)
        _FallOffintensity ("Fall Off Intensity", Float) = 1
        _FallOffthred ("Fall Off Threshold", Float) = 0.5
        _FallOffweight ("Fall Off Weight", Float) = 0.5
        _TintColor ("Tint Color", Color) = (1, 1, 1, 1)
        _NcMeshColor ("Nc Mesh Color", Color) = (1, 1, 1, 1)
        [Enum(UnityEngine.Rendering.BlendMode)] _SrcBlend ("Src Blend", Float) = 1
        [Enum(UnityEngine.Rendering.BlendMode)] _DstBlend ("Dst Blend", Float) = 0
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 0
        [Enum(Off, 0, On, 1)] _ZWrite ("ZWrite", Float) = 1
        [Enum(UnityEngine.Rendering.CompareFunction)] _ZTest ("ZTest", Float) = 4
    }
    SubShader
    {
        Tags { "Queue" = "Transparent+99" "RenderType" = "Opaque" "IgnoreProjector" = "True" }
        Blend [_SrcBlend] [_DstBlend]
        ZWrite [_ZWrite]
        ZTest [_ZTest]
        Cull [_Cull]

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            sampler2D _RampMap;
            fixed4 _BrightColor;
            fixed4 _DarkColor;
            fixed4 _FlareColor;
            half _FallOffintensity;
            half _FallOffthred;
            half _FallOffweight;
            fixed4 _TintColor;
            fixed4 _NcMeshColor;

            // FxLight 写入 (w = 1 表示已设置)
            float4 _FxLightDir;
            float4 _FxLightColor;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float4 color : COLOR;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                fixed4 color : COLOR;
                float2 uv : TEXCOORD0;
                float3 normal : TEXCOORD1;
                float3 viewDir : TEXCOORD2;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.color = v.color;
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.normal = UnityObjectToWorldNormal(v.normal);
                o.viewDir = WorldSpaceViewDir(v.vertex);
                return o;
            }

            fixed4 frag(v2f i, fixed facing : VFACE) : SV_Target
            {
                float3 n = normalize(i.normal) * (facing > 0 ? 1 : -1);
                float3 v = normalize(i.viewDir);
                bool lit = _FxLightDir.w > 0.5;
                float3 toLight = lit ? -normalize(_FxLightDir.xyz) : v;
                float3 lightColor = lit ? _FxLightColor.rgb : float3(1, 1, 1);

                float halfLambert = dot(n, toLight) * 0.5 + 0.5;
                float ramp = tex2D(_RampMap, float2(halfLambert, 0.5)).r;
                float3 shade = lerp(_DarkColor.rgb, _BrightColor.rgb, ramp);

                float fresnel = 1 - saturate(dot(n, v));
                float rim = pow(saturate((fresnel - _FallOffthred) / max(1 - _FallOffthred, 1e-3)), max(_FallOffintensity, 1e-3)) * _FallOffweight * ramp;

                fixed4 tex = tex2D(_MainTex, i.uv);
                fixed4 tint = i.color * _TintColor * _NcMeshColor;
                float3 rgb = tex.rgb * shade * lightColor * tint.rgb + _FlareColor.rgb * rim * lightColor;
                return fixed4(rgb, tex.a * tint.a);
            }
            ENDCG
        }
    }
}
