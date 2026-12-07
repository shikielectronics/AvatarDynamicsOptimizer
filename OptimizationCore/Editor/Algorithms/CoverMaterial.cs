using System;
using System.Collections.Generic;
using UnityEngine;
namespace SHIKI.AvatarOptimization
{
    // 1回の解析中だけ成功したアルファマスクを共有する。失敗はキャッシュしない。
    internal sealed class CoverMaterialCache : IDisposable
    {
        private readonly Dictionary<Material, CoverMaterial> materials = new Dictionary<Material, CoverMaterial>();
        internal bool TryGet(Material material, out CoverMaterial coverage) => materials.TryGetValue(material, out coverage);
        internal void Store(Material material, CoverMaterial coverage)
        {
            if (material != null && coverage != null) materials[material] = coverage;
        }
        public void Dispose()
        {
            foreach (var coverage in materials.Values) coverage?.Dispose();
            materials.Clear();
        }
    }

    internal sealed class CoverMaterial : IDisposable
    {
        private byte[] alphaData;
        private int maskWidth, maskHeight;
        private TextureWrapMode wrapU = TextureWrapMode.Repeat, wrapV = TextureWrapMode.Repeat;
        private Vector2 scale = Vector2.one, offset = Vector2.zero;
        private float cutoff, factor = 1;
        private bool point;
        internal bool UsesAlpha => alphaData != null;
        internal static bool IsSkirt(string label) => OptimizationNameTokens.ContainsAny(label, "skirt", "スカート");
        internal static bool Transparent(Material m) => m && m.shader &&
            (m.GetTag("RenderType",false,"")=="Transparent" || m.shader.name.IndexOf("transparent",StringComparison.OrdinalIgnoreCase)>=0 || F(m,"_Mode")>=2 || F(m,"_Surface")!=0);

        internal static int Facing(Material m) => !m.HasProperty("_Cull") ? 1 : F(m,"_Cull")==0 ? 0 : F(m,"_Cull")==1 ? -1 : 1;

        private static bool IsLilToon(Material m) => m && m.shader && m.shader.name.IndexOf("liltoon", StringComparison.OrdinalIgnoreCase) >= 0;

        private static byte[] ExtractAlphaBytes(Texture tex, out int width, out int height)
        {
            if (tex is Texture2D t2d && t2d.isReadable)
            {
                try
                {
                    width = t2d.width;
                    height = t2d.height;
                    var pixels = t2d.GetPixels32();
                    if (pixels != null && pixels.Length == width * height)
                    {
                        var data = new byte[pixels.Length];
                        for (int i = 0; i < pixels.Length; i++) data[i] = pixels[i].a;
                        return data;
                    }
                }
                catch (UnityException) { }
            }

            width = tex ? Mathf.Max(1, tex.width) : 4;
            height = tex ? Mathf.Max(1, tex.height) : 4;
            var rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var prev = RenderTexture.active;
            Texture2D tmp = null;
            try
            {
                Graphics.Blit(tex ? tex : Texture2D.whiteTexture, rt);
                RenderTexture.active = rt;
                tmp = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
                tmp.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                var raw = tmp.GetRawTextureData<Color32>();
                var data = new byte[raw.Length];
                for (int i = 0; i < raw.Length; i++) data[i] = raw[i].a;
                return data;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
                if (tmp) UnityEngine.Object.DestroyImmediate(tmp);
            }
        }

        internal static bool Supported(Material m) => m && m.shader &&
            (IsLilToon(m) || m.shader.name.IndexOf("mtoon",StringComparison.OrdinalIgnoreCase)>=0 ||
             m.shader.name=="Standard" || m.shader.name=="Unlit/Texture" || m.shader.name=="Unlit/Color");
        // 実描画で視線を遮るか。半透明・ディゾルブ・毛/屈折/宝石・未設定は遮らない。
        // cutout可否はこの判定に入れない(アルファを読めない変種は不透明として扱う)。
        internal static bool Occludes(Material m)
        {
            if(!m || !m.shader)return false;
            string name=m.shader.name.ToLowerInvariant();
            if(name.Contains("fur")||name.Contains("refraction")||name.Contains("gem"))return false;
            if(Transparent(m))return false;
            if(F(m,"_UseDissolve")!=0 || (m.HasProperty("_DissolveParams") && m.GetVector("_DissolveParams").x!=0))return false;
            return true;
        }
        private static float F(Material m,string p) => m.HasProperty(p)?m.GetFloat(p):0;
        internal static string Rejection(Material m, bool allowCutout)
        {
            if(!m || !m.shader)return "材質またはShaderが未設定";
            string name=m.shader.name.ToLowerInvariant(), tag=m.GetTag("RenderType",false,"");
            if(IsSkirt(m.name))return "スカート材質を除外";
            if(!Supported(m))return "非対応Shader";
            if(name.Contains("fur")||name.Contains("refraction")||name.Contains("gem"))return "毛・屈折・宝石の特殊描画";
            if(tag=="Transparent" || name.Contains("transparent") || F(m,"_Mode")>=2 || F(m,"_Surface")!=0)return "半透明描画";
            if(F(m,"_UseDissolve")!=0 || (m.HasProperty("_DissolveParams") && m.GetVector("_DissolveParams").x!=0))return "ディゾルブ有効";
            bool cutout=tag=="TransparentCutout" || name.Contains("cutout") || F(m,"_AlphaClip")!=0 || F(m,"_Mode")==1;
            if(cutout)return allowCutout && (IsLilToon(m)||m.shader.name=="Standard") ? null : "カットアウト（アルファ判定対象外）";
            if(tag!="Opaque")return "RenderTypeがOpaqueではない";
            // RenderQueueは描画順であり、不透明度ではない。OpaqueのカスタムQueueだけでは除外しない。
            return null;
        }
        internal static CoverMaterial Create(Material material)
        {
            string reason=Rejection(material,true);
            if(reason!=null)throw new InvalidOperationException(reason);
            var result=new CoverMaterial();
            if(Rejection(material,false)==null)return result;
            try
            {
                var tex=material.HasProperty("_MainTex")?material.GetTexture("_MainTex"):null;
                if(tex && (tex.wrapModeU==TextureWrapMode.MirrorOnce || tex.wrapModeV==TextureWrapMode.MirrorOnce))throw new InvalidOperationException("MirrorOnceのアルファ判定は対象外です。");
                int size=4;
                foreach(string p in material.GetTexturePropertyNames()) {
                    var t=material.GetTexture(p);if(t)size=Mathf.Max(size,Mathf.Max(t.width,t.height));
                }
                if(size>8192)throw new InvalidOperationException("8192pxを超えるため、穴を潰す縮小をせず判定を省略します。");
                result.alphaData = ExtractAlphaBytes(tex, out result.maskWidth, out result.maskHeight);
                if (result.alphaData == null || result.maskWidth <= 0 || result.maskHeight <= 0)
                    throw new InvalidOperationException("アルファ画像を読み込めません。");
                result.factor = material.HasProperty("_Color") ? material.GetColor("_Color").a : 1;
                if(tex) {result.wrapU=tex.wrapModeU;result.wrapV=tex.wrapModeV;result.point=tex.filterMode==FilterMode.Point;}
                if(material.HasProperty("_MainTex")) {result.scale=material.GetTextureScale("_MainTex");result.offset=material.GetTextureOffset("_MainTex");}
                float value=material.HasProperty("_Cutoff")?material.GetFloat("_Cutoff"):.5f;
                if(float.IsNaN(value)||float.IsInfinity(value)||float.IsNaN(result.factor)||float.IsInfinity(result.factor))throw new InvalidOperationException("アルファ設定が非有限です。");
                result.cutoff=Mathf.Clamp01(value+.05f);
                return result;
            }
            catch {result.Dispose();throw;}
        }
        internal bool Covers(Vector2 uv)
        {
            var data = alphaData;
            if (data == null) return true;
            float u = uv.x * scale.x + offset.x;
            float v = uv.y * scale.y + offset.y;
            if (float.IsNaN(u) || float.IsInfinity(u) || float.IsNaN(v) || float.IsInfinity(v)) return false;
            int w = maskWidth, h = maskHeight;
            float alpha;
            if (point)
            {
                float wu = Wrap(u, wrapU), wv = Wrap(v, wrapV);
                int ix = (int)(wu * w); if (ix >= w) ix = w - 1; else if (ix < 0) ix = 0;
                int iy = (int)(wv * h); if (iy >= h) iy = h - 1; else if (iy < 0) iy = 0;
                alpha = data[iy * w + ix] * (1f / 255f);
            }
            else
            {
                float wu = Wrap(u, wrapU);
                float wv = Wrap(v, wrapV);
                float fx = wu * w - 0.5f;
                float fy = wv * h - 0.5f;
                int x0 = (int)Math.Floor(fx);
                int y0 = (int)Math.Floor(fy);
                float tx = fx - x0;
                float ty = fy - y0;
                int x1 = x0 + 1;
                int y1 = y0 + 1;
                x0 = WrapIndex(x0, w, wrapU);
                x1 = WrapIndex(x1, w, wrapU);
                y0 = WrapIndex(y0, h, wrapV);
                y1 = WrapIndex(y1, h, wrapV);
                int row0 = y0 * w;
                int row1 = y1 * w;
                float a00 = data[row0 + x0];
                float a10 = data[row0 + x1];
                float a01 = data[row1 + x0];
                float a11 = data[row1 + x1];
                float a0 = a00 + (a10 - a00) * tx;
                float a1 = a01 + (a11 - a01) * tx;
                alpha = (a0 + (a1 - a0) * ty) * (1f / 255f);
            }
            return alpha * factor >= cutoff;
        }
        private static int WrapIndex(int idx, int size, TextureWrapMode mode)
        {
            if ((uint)idx < (uint)size) return idx;
            if (mode == TextureWrapMode.Clamp) return idx < 0 ? 0 : size - 1;
            if (mode == TextureWrapMode.Mirror)
            {
                int period = size * 2;
                int m = ((idx % period) + period) % period;
                return m < size ? m : period - 1 - m;
            }
            int r = idx % size;
            return r < 0 ? r + size : r;
        }
        private static float Wrap(float v,TextureWrapMode mode) => mode==TextureWrapMode.Clamp?Mathf.Clamp01(v):mode==TextureWrapMode.Mirror?Mathf.PingPong(v,1):Mathf.Repeat(v,1);
        public void Dispose() { alphaData = null; }
    }
}
