// 原版特效总 Shader Hidden/Effect/Base_* 的移植 (按 GLES3 反编译代码逐项还原，属性名与原版一致，材质参数由 export_effects.py 原样带上)：
//   - 各贴图 UV = 旋转 (uv × ST + RollUV.xy × 时间 - 0.5，角度 RollUV.w × 时间 + RollUV.z) + 0.5
//   - MF_DISTORTION：扭曲图 (xy × 2 - 1) × _Dist.xy (随主贴图纵向按 _Dist.w 衰减) 偏移主贴图 / 遮罩 UV
//   - MF_MASK：遮罩 (a 或 r × a) 经 _MaskInt / _MaskFea 平滑后乘到透明度，并可调制扭曲强度
//   - MF_DISSOLVE：溶解图与阈值 _DissInt (可由遮罩 / 粒子透明度驱动) 按 _DissFea 软边裁切
//   - 颜色 = 贴图 (可灰度) × _Color (背面可用 _Color1) × 顶点色 (rgb × _MainInt) × _NcMeshColor；_CurBlendMode 2 预乘、3 正片叠底
// 原版时间 _KHTime.y (秒) 用 Unity 内置 _Time.y；原版 MF_POLARCOORD / MF_MASK2 / MF_RIM / MF_VERTOFFSET 等未使用的关键字未移植
// 混合 / 剔除由 _SrcBlend / _DstBlend / _Cull 决定 (原版 _BlendSrc / _BlendDst / _CullMode 的值)；深度按工程 2D 约定不写不测
Shader "KiHan/Effect/Base"
{
    Properties
    {
        _MainTex ("Main Texture", 2D) = "white" {}
        _Color ("Color", Color) = (1, 1, 1, 1)
        _Color1 ("Back Color", Color) = (1, 1, 1, 1)
        _Toggle_Color1 ("Use Back Color", Float) = 0
        _MainInt ("Main Intensity", Float) = 1
        _MainAlpha ("Main Alpha", Float) = 1
        _MainRollUV ("Main Roll UV (xy 速度, z 角度, w 角速度)", Vector) = (0, 0, 0, 0)
        _Toggle_Main_ClampUV ("Main Clamp UV", Float) = 0
        _Toggle_AsGray ("As Gray", Float) = 0
        _Toggle_Particle_Transparent ("Vertex Alpha", Float) = 1
        _NcMeshColor ("Nc Mesh Color", Color) = (1, 1, 1, 1)
        _CurBlendMode ("Blend Mode (2 预乘, 3 正片叠底)", Float) = 0

        _MaskTex ("Mask", 2D) = "white" {}
        _MaskRollUV ("Mask Roll UV", Vector) = (0, 0, 0, 0)
        _MaskInt ("Mask Intensity", Float) = 1
        _MaskFea ("Mask Feather", Float) = 1
        _Toggle_Mask_Apha_Red ("Mask Uses Red", Float) = 0
        _Toggle_Mask_ClampUV ("Mask Clamp UV", Float) = 0
        _Toggle_Mask_Alpha ("Mask Alpha", Float) = 1
        _Toggle_Mask_Distortion ("Mask Scales Distortion", Float) = 0
        _Toggle_Mask_Dist_Reverse ("Mask Distortion Reverse", Float) = 0
        _Toggle_Mask_Dissolve ("Mask Drives Dissolve", Float) = 0

        _DistTex ("Distortion", 2D) = "gray" {}
        _DistRollUV ("Distortion Roll UV", Vector) = (0, 0, 0, 0)
        _Dist ("Distortion (xy 强度, w 纵向衰减)", Vector) = (0, 0, 0, 0)
        _Toggle_Distortion_Mask ("Distort Mask", Float) = 0
        _Toggle_Distortion_Ignore_MainTex ("Distortion Ignores Main", Float) = 0

        _DissTex ("Dissolve", 2D) = "white" {}
        _DissRollUV ("Dissolve Roll UV", Vector) = (0, 0, 0, 0)
        _DissInt ("Dissolve Threshold", Float) = 0
        _DissFea ("Dissolve Feather", Float) = 0
        _Toggle_Dissolve_Apha_Red ("Dissolve Uses Red", Float) = 1
        _Toggle_Particle_Dissolve ("Vertex Alpha Drives Dissolve", Float) = 0

        [Enum(UnityEngine.Rendering.BlendMode)] _SrcBlend ("Src Blend", Float) = 5
        [Enum(UnityEngine.Rendering.BlendMode)] _DstBlend ("Dst Blend", Float) = 10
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
            #pragma target 3.0
            #pragma shader_feature_local MF_MASK
            #pragma shader_feature_local MF_DISTORTION
            #pragma shader_feature_local MF_DISSOLVE
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            float4 _MainRollUV;
            fixed4 _Color;
            fixed4 _Color1;
            half _Toggle_Color1;
            half _MainInt;
            half _MainAlpha;
            half _Toggle_Main_ClampUV;
            half _Toggle_AsGray;
            half _Toggle_Particle_Transparent;
            fixed4 _NcMeshColor;
            half _CurBlendMode;

            sampler2D _MaskTex;
            float4 _MaskTex_ST;
            float4 _MaskRollUV;
            float _MaskInt;
            float _MaskFea;
            half _Toggle_Mask_Apha_Red;
            half _Toggle_Mask_ClampUV;
            half _Toggle_Mask_Alpha;
            half _Toggle_Mask_Distortion;
            half _Toggle_Mask_Dist_Reverse;
            half _Toggle_Mask_Dissolve;

            sampler2D _DistTex;
            float4 _DistTex_ST;
            float4 _DistRollUV;
            float4 _Dist;
            half _Toggle_Distortion_Mask;
            half _Toggle_Distortion_Ignore_MainTex;

            sampler2D _DissTex;
            float4 _DissTex_ST;
            float4 _DissRollUV;
            float _DissInt;
            float _DissFea;
            half _Toggle_Dissolve_Apha_Red;
            half _Toggle_Particle_Dissolve;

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
                float2 uvMain : TEXCOORD0;
                float4 uvMaskDiss : TEXCOORD1;
                float4 uvDist : TEXCOORD2; // xy UV, zw 扭曲强度
            };

            // uv × ST + 滚动 → 绕 (0.5, 0.5) 旋转；centered 返回旋转后相对中心的坐标
            float2 RollUv(float2 uv, float4 st, float4 roll, out float2 centered)
            {
                float t = _Time.y;
                float2 p = uv * st.xy + st.zw + roll.xy * t - 0.5;
                float s, c;
                sincos(radians(roll.w * t + roll.z), s, c);
                centered = float2(c * p.x - s * p.y, s * p.x + c * p.y);
                return centered + 0.5;
            }

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.color = fixed4(v.color.rgb * _MainInt, v.color.a);
                float2 centered;
                o.uvMain = RollUv(v.uv, _MainTex_ST, _MainRollUV, centered);
                float2 unused;
                o.uvMaskDiss.xy = RollUv(v.uv, _MaskTex_ST, _MaskRollUV, unused);
                o.uvMaskDiss.zw = RollUv(v.uv, _DissTex_ST, _DissRollUV, unused);
                o.uvDist.xy = RollUv(v.uv, _DistTex_ST, _DistRollUV, unused);
                o.uvDist.zw = (1 - _Dist.w * (centered.y + 1) * 0.5) * _Dist.xy;
                return o;
            }

            float SmoothUnit(float x)
            {
                x = saturate(x);
                return x * x * (3 - 2 * x);
            }

            fixed4 frag(v2f i, fixed facing : VFACE) : SV_Target
            {
                float mask = 1;      // 遮罩平滑值
                float maskAlpha = 1;
                float2 mainOffset = 0;
#if MF_DISTORTION
                float2 distOffset = (tex2D(_DistTex, i.uvDist.xy).xy * 2 - 1) * i.uvDist.zw;
#endif
#if MF_MASK
                float2 maskUv = _Toggle_Mask_ClampUV > 0 ? saturate(i.uvMaskDiss.xy) : i.uvMaskDiss.xy;
  #if MF_DISTORTION
                if (_Toggle_Distortion_Mask > 0) maskUv += distOffset;
  #endif
                fixed2 m = tex2D(_MaskTex, maskUv).ra;
                float value = lerp(m.y, m.x * m.y, _Toggle_Mask_Apha_Red);
                float over = _MaskInt > 1 ? _MaskInt - 1 : 0;
                mask = SmoothUnit((_MaskInt * (value - 1) + 1 - over + (1 - _MaskInt) * _MaskFea) / _MaskFea);
                maskAlpha = _Toggle_Mask_Alpha > 0 ? mask : 1;
#endif
#if MF_DISTORTION
                float distScale = 1;
  #if MF_MASK
                if (_Toggle_Mask_Distortion > 0) distScale = _Toggle_Mask_Dist_Reverse > 0 ? 1 - mask : mask;
  #endif
                mainOffset = _Toggle_Distortion_Ignore_MainTex > 0 ? 0 : distOffset * distScale;
#endif
                float2 mainUv = i.uvMain + mainOffset;
                if (_Toggle_Main_ClampUV > 0) mainUv = saturate(mainUv);
                fixed4 tex = tex2D(_MainTex, mainUv);

                fixed4 tint = facing > 0 ? _Color : lerp(_Color, _Color1, _Toggle_Color1);
                fixed4 color = tint * i.color * _NcMeshColor;
                float alpha = tex.a * (_Toggle_Particle_Transparent > 0 ? color.a : 1) * maskAlpha;
#if MF_DISSOLVE
                float threshold = lerp(_DissInt, lerp(1, _DissInt, mask), _Toggle_Mask_Dissolve);
                fixed2 d = tex2D(_DissTex, i.uvMaskDiss.zw).ra;
                float dissolve = lerp(d.y, d.x, _Toggle_Dissolve_Apha_Red);
                float feather = max(_DissFea, 1e-6);
                alpha *= SmoothUnit(((1 - threshold) * feather + dissolve - threshold - _Toggle_Particle_Dissolve * (1 - color.a)) / feather);
#endif
                alpha = saturate(alpha * _MainAlpha);

                float gray = dot(tex.rgb, float3(0.299, 0.587, 0.184));
                float3 rgb = color.rgb * lerp(tex.rgb, gray.xxx, _Toggle_AsGray);
                if (_CurBlendMode > 1.5 && _CurBlendMode < 2.5) rgb *= alpha;
                else if (_CurBlendMode > 2.5 && _CurBlendMode < 3.5) rgb = lerp(1, rgb, alpha);
                return fixed4(rgb, alpha);
            }
            ENDCG
        }
    }
}
