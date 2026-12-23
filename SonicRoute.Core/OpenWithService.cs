using System.IO;

namespace SonicRoute.Core
{
    public static class OpenWithService
    {
        /// <summary>规范化扩展名（.mp3）；传入 EXE 等无关联扩展名或空值时返回空串。</summary>
        public static string NormalizeExtension(string? filePathOrExtension)
        {
            var s = (filePathOrExtension ?? "").Trim();
            if (s.Length == 0) return "";
            string ext;
            if (s[0] == '.' && s.IndexOf('\\') < 0 && s.IndexOf('/') < 0) ext = s;
            else
            {
                try { ext = Path.GetExtension(s); }
                catch { return ""; }
            }
            return ext.Length <= 1 ? "" : ext.ToLowerInvariant();
        }
    }
}
