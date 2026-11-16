// 原版 KHShader/Effect/ScreenDistortion 的移植 (只移植 _UseAlgorithmVersion = 0 的波纹扭曲，90081 全部材质都用这一版)：
//   屏幕 UV += 遮罩.a × 波纹图.xy × _WarpPower × 顶点色.a × _NcMeshColor.a × _DistortionDir.xy，采样抓屏
//   - 波纹图 UV：uv × ST 后交换 xy、绕中心旋转 _WaveMapRot 度，再按 (_WaveMapX, _WaveMapY) × _Time.z 滚动
//   - 原版遮罩用 UV3 (网格第三套 UV)，工程网格只导出两套，改用 UV0
//   - 透明度 = lerp(1, 顶点色.a, _EnableVertexColorAlpha)
// 抓屏用具名 GrabPass (每帧只抓一次)，同帧的多个扭曲物件共用
Shader "KiHan/Effect/ScreenDistortion"
{
    Properties
    {
        _WaveMap ("Wave Map", 2D) = "gray" {}
        _WaveMapX ("Wave Speed X", Float) = 0
        _WaveMapY ("Wave Speed Y", Float) = 0
        _WaveMapRot ("Wave Rotation", Float) = 0
        _MaskTex ("Mask", 2D) = "white" {}
        _WarpPower ("Warp Power", Float) = 0.05
        _DistortionDir ("Distortion Direction", Vector) = (1, 1, 0, 0)
        _NcMeshColor ("Nc Mesh Color", Color) = (1, 1, 1, 1)
        _EnableVertexColorAlpha ("Vertex Alpha", Float) = 0
        [Enum(UnityEngine.Rendering.BlendMode)] _SrcBlend ("Src Blend", Float) = 5
        [Enum(UnityEngine.Rendering.BlendMode)] _DstBlend ("Dst Blend", Float) = 10
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 0
        [Enum(Off, 0, On, 1)] _ZWrite ("ZWrite", Float) = 0
        [Enum(UnityEngine.Rendering.CompareFunction)] _ZTest ("ZTest", Float) = 8
    }
    SubShader
    {
        Tags { "Queue" = "Transparent+100" "RenderType" = "Transparent" "IgnoreProjector" = "True" }

        GrabPass { "_KHDistortionGrab" }

        Pass
        {
            Blend [_SrcBlend] [_DstBlend]
            ZWrite [_ZWrite]
            ZTest [_ZTest]
            Cull [_Cull]

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _KHDistortionGrab;
            sampler2D _WaveMap;
            float4 _WaveMap_ST;
            float _WaveMapX;
            float _WaveMapY;
            float _WaveMapRot;
            sampler2D _MaskTex;
            float4 _MaskTex_ST;
            float _WarpPower;
            float4 _DistortionDir;
            fixed4 _NcMeshColor;
            float _EnableVertexColorAlpha;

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
                float4 grab : TEXCOORD0;
                float4 uv : TEXCOORD1; // xy 波纹图, zw 遮罩
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.grab = ComputeGrabScreenPos(o.pos);
                o.color = v.color;
                float2 p = v.uv.yx * _WaveMap_ST.yx + _WaveMap_ST.wz - 0.5;
                float s, c;
                sincos(radians(_WaveMapRot), s, c);
                float2 rotated = float2(p.y * c - s * p.x, p.x * c + s * p.y) + 0.5;
                o.uv.xy = rotated + _Time.z * float2(_WaveMapX, _WaveMapY);
                o.uv.zw = TRANSFORM_TEX(v.uv, _MaskTex);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float mask = tex2D(_MaskTex, i.uv.zw).a;
                float2 wave = tex2D(_WaveMap, i.uv.xy).xy;
                float2 offset = mask * wave * _WarpPower * i.color.a * _NcMeshColor.a * _DistortionDir.xy;
                float2 screen = i.grab.xy / i.grab.w + offset;
                fixed3 rgb = tex2D(_KHDistortionGrab, screen).rgb;
                return fixed4(rgb, lerp(1, i.color.a, _EnableVertexColorAlpha));
            }
            ENDCG
        }
    }
}
