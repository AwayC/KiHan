// 原版 MoreFun/Unlit Add / Blend Two Textures With Color 的移植：主贴图走 UV0，混合贴图走 UV2 (网格第二套 UV)
//   - Add (默认)：颜色 = 主贴图 × 混合贴图 × _Color × 顶点色 × _NcMeshColor
//   - FX_BLEND_ALPHA (Blend 版)：颜色 = 主贴图 × _Color × 顶点色，透明度再乘 混合贴图.r × _Color.a
// 混合 / 剔除由 _SrcBlend / _DstBlend / _Cull 决定 (原版 Add 版 SrcAlpha One、Blend 版 SrcAlpha OneMinusSrcAlpha，均剔除背面)
Shader "KiHan/Effect/TwoTextures"
{
    Properties
    {
        _MainTex ("Main Texture", 2D) = "white" {}
        _BlendTex ("Blend Texture", 2D) = "white" {}
        _Color ("Color", Color) = (1, 1, 1, 1)
        _NcMeshColor ("Nc Mesh Color", Color) = (1, 1, 1, 1)
        [Toggle(FX_BLEND_ALPHA)] _BlendAlpha ("Blend Texture As Alpha", Float) = 0
        [Enum(UnityEngine.Rendering.BlendMode)] _SrcBlend ("Src Blend", Float) = 5
        [Enum(UnityEngine.Rendering.BlendMode)] _DstBlend ("Dst Blend", Float) = 1
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 2
        [Enum(Off, 0, On, 1)] _ZWrite ("ZWrite", Float) = 0
        [Enum(UnityEngine.Rendering.CompareFunction)] _ZTest ("ZTest", Float) = 8
    }
    SubShader
    {
        Tags { "Queue" = "Transparent+100" "RenderType" = "Transparent" "IgnoreProjector" = "True" "PreviewType" = "Plane" }
        Blend [_SrcBlend] [_DstBlend]
        ZWrite [_ZWrite]
        ZTest [_ZTest]
        Cull [_Cull]

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma shader_feature_local FX_BLEND_ALPHA
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            sampler2D _BlendTex;
            float4 _BlendTex_ST;
            fixed4 _Color;
            fixed4 _NcMeshColor;

            struct appdata
            {
                float4 vertex : POSITION;
                float4 color : COLOR;
                float2 uv : TEXCOORD0;
                float2 uv2 : TEXCOORD1;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                fixed4 color : COLOR;
                float4 uv : TEXCOORD0;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.color = v.color;
                o.uv = float4(TRANSFORM_TEX(v.uv, _MainTex), TRANSFORM_TEX(v.uv2, _BlendTex));
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                fixed4 main = tex2D(_MainTex, i.uv.xy);
                fixed4 blend = tex2D(_BlendTex, i.uv.zw);
#if FX_BLEND_ALPHA
                fixed4 c = main * _Color * i.color;
                c.a *= blend.r * _Color.a;
                return c;
#else
                return main * blend * _Color * i.color * _NcMeshColor;
#endif
            }
            ENDCG
        }
    }
}
