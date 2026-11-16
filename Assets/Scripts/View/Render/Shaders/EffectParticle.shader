// 原版单贴图特效 Shader 的合并移植 (export_effects.py 按原版 Shader 名设置参数)：
//   颜色 = _Multiplier × 顶点色 × _TintColor × _NcMeshColor × 贴图 (× FX_MASK 遮罩)
//   - Mobile/Particles/*_New、KH Sprite、Sprites/Default：_Multiplier = 1
//   - Unity 旧版粒子 (Particles/Additive、Alpha Blended)、Particles/*_Mirror、FXMaker/Mask * Tint：_Multiplier = 2
//   - _NcMeshColor：原版 NcCurveAnimation 网格颜色曲线写入的颜色 (默认白)
//   - _MirrorType：Particles/*_Mirror 的 UV 变换 (-1 不变换，0 翻转 U，1 翻转 V，2 翻转 UV，3 (1-v, u)，4 (v, 1-u))
// 混合 / 剔除来自原版 Shader 的渲染状态 (_SrcBlend / _DstBlend / _Cull)；
// 2D 战斗中特效总是画在角色之上：默认不写深度、不做深度测试 (_ZWrite 0 / _ZTest Always)，只有不透明 3D 物件写深度
Shader "KiHan/Effect/Particle"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _TintColor ("Tint Color", Color) = (0.5, 0.5, 0.5, 0.5)
        _NcMeshColor ("Nc Mesh Color", Color) = (1, 1, 1, 1)
        _Multiplier ("Color Multiplier", Float) = 2
        _MirrorType ("Mirror UV", Float) = -1
        [Toggle(FX_MASK)] _UseMask ("Use Mask", Float) = 0
        _Mask ("Mask", 2D) = "white" {}
        [Enum(UnityEngine.Rendering.BlendMode)] _SrcBlend ("Src Blend", Float) = 5
        [Enum(UnityEngine.Rendering.BlendMode)] _DstBlend ("Dst Blend", Float) = 1
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 0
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
            #pragma shader_feature_local FX_MASK
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            sampler2D _Mask;
            float4 _Mask_ST;
            fixed4 _TintColor;
            fixed4 _NcMeshColor;
            half _Multiplier;
            float _MirrorType;

            struct appdata
            {
                float4 vertex : POSITION;
                float4 color : COLOR;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                fixed4 color : COLOR;
                float2 uv : TEXCOORD0;
#if FX_MASK
                float2 maskUv : TEXCOORD1;
#endif
            };

            float2 MirrorUv(float2 uv)
            {
                if (_MirrorType < -0.5) return uv;
                if (_MirrorType < 0.5) return float2(1 - uv.x, uv.y);
                if (_MirrorType < 1.5) return float2(uv.x, 1 - uv.y);
                if (_MirrorType < 2.5) return 1 - uv;
                if (_MirrorType < 3.5) return float2(1 - uv.y, uv.x);
                return float2(uv.y, 1 - uv.x);
            }

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.color = v.color;
                o.uv = MirrorUv(TRANSFORM_TEX(v.uv, _MainTex));
#if FX_MASK
                o.maskUv = TRANSFORM_TEX(v.uv, _Mask);
#endif
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                fixed4 c = _Multiplier * i.color * _TintColor * _NcMeshColor * tex2D(_MainTex, i.uv);
#if FX_MASK
                c *= tex2D(_Mask, i.maskUv);
#endif
                return c;
            }
            ENDCG
        }
    }
}
