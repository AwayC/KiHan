// 原版 KHShader/Effect/KHTwisterSwirl 的移植 (脚本 1162 虚化，按原版 GLES3 程序逐行还原)：
//   两组 UV 采样同一张噪声法线图 (第二组交换 xy)：偏移 = (n0.xy + n1.xy - 1) × _Strength0 × _Strength1 × 顶点色.r × 遮罩 (第三组 UV 的 .a) × 2，
//   屏幕 UV += 偏移后采样抓屏，不透明输出 (原版没有 Blend，透明度 = 顶点色.a 不参与混合)
//   - UV0 = uv × _UVST0.zw + _UVST0.xy；UV1 = uv.yx × _UVST1.wz + _UVST1.yx；UV2 = uv × _UVST2.zw + _UVST2.xy
//   - 原版 KHTwisterSwirlUnit 逐帧改偏移 (代码在 il2cpp 里读不到)，工程由 ActorView 按频率随机跳变 _UVST0 / _UVST1 的偏移
// 抓屏与 KiHan/Effect/ScreenDistortion 共用具名 GrabPass (每帧只抓一次)
Shader "KiHan/Effect/TwisterSwirl"
{
    Properties
    {
        _NormalTex ("NormalTex", 2D) = "bump" {}
        _Strength0 ("Strength0", Float) = 1
        _Strength1 ("Strength1", Float) = 0.02
        _UVST0 ("UVST0", Vector) = (0.04, 0.04, 0.1, 0.3)
        _UVST1 ("UVST1", Vector) = (0.04, 0.04, 0.1, 0)
        _UVST2 ("UVST2", Vector) = (1, 1, 1, 1)
    }
    SubShader
    {
        Tags { "Queue" = "Transparent+100" "RenderType" = "Transparent" "IgnoreProjector" = "True" }

        GrabPass { "_KHDistortionGrab" }

        Pass
        {
            ZWrite Off
            ZTest Always
            Cull Off

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _KHDistortionGrab;
            sampler2D _NormalTex;
            float _Strength0;
            float _Strength1;
            float4 _UVST0;
            float4 _UVST1;
            float4 _UVST2;

            struct appdata
            {
                float4 vertex : POSITION;
                float4 color : COLOR;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float4 grab : TEXCOORD0;
                float2 uv0 : TEXCOORD1;
                float2 uv1 : TEXCOORD2;
                float2 uv2 : TEXCOORD3;
                float strength : TEXCOORD4;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.grab = ComputeGrabScreenPos(o.pos);
                o.uv0 = v.uv * _UVST0.zw + _UVST0.xy;
                o.uv1 = v.uv.yx * _UVST1.wz + _UVST1.yx;
                o.uv2 = v.uv * _UVST2.zw + _UVST2.xy;
                o.strength = _Strength1 * _Strength0 * v.color.r;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float2 n = tex2D(_NormalTex, i.uv0).xy + tex2D(_NormalTex, i.uv1).xy - 1.0;
                float mask = tex2D(_NormalTex, i.uv2).a;
                float2 offset = n * i.strength * mask * 2.0;
                return fixed4(tex2D(_KHDistortionGrab, i.grab.xy / i.grab.w + offset).rgb, 1);
            }
            ENDCG
        }
    }
}
