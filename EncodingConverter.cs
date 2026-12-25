using System;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;

namespace StructuralLayoutEngine
{
    public static class EncodingConverter
    {
        private static readonly string Tcvn3Chars =
            "¸µ¶·¹¨¾»¼½Æ©ÊÇÈÉËÐÌÎÏÑªÕÒÓÔÖÝ×ØÜÞßÕàáãä«èåæçé¬íêëìîóïñòô­øõö÷ùýúûüþ¡¢£¤¥§®";
        private static readonly string UnicodeFromTcvn3 =
            "áàảãạăắằẳẵặâấầẩẫậéèẻẽẹêếềểễệíìỉĩịóòỏõọôốồổỗộơớờởỡợúùủũụưứừửữựýỳỷỹỵĂÂĐÊÔƠƯđ";

        public static int DetectEncoding(TextStyleTableRecord style, string sampleText)
        {
            if (style != null)
            {
                string fontName = (style.FileName + " " + style.Font.TypeFace).ToLower();
                if (fontName.Contains(".vn") || fontName.Contains("vntime") || fontName.Contains("vnarial") ||
                    fontName.Contains("tc_") || fontName.Contains("vns") || fontName.Contains("abc"))
                    return 2; // TCVN3

                if (fontName.Contains("vni") || fontName.Contains("v_"))
                    return 3; // VNI-Windows
            }

            if (!string.IsNullOrEmpty(sampleText))
            {
                if (sampleText.Contains("IEÁ") || sampleText.Contains("AÀ") || sampleText.Contains("OÄ") ||
                    sampleText.Contains("AØ") || sampleText.Contains("ÖÙ") || sampleText.Contains("Ñ"))
                    return 3; // VNI

                foreach (char c in sampleText)
                {
                    if ((c >= 180 && c <= 254 && Tcvn3Chars.IndexOf(c) >= 0) ||
                        c == '\u00a1' || c == '\u00a2' || c == '\u00a7' || c == '\u00ae')
                        return 2; // TCVN3
                }
            }
            return 1; // Unicode
        }

        /// <summary>
        /// Dịch ngược mọi chuỗi từ TCVN3 hoặc VNI về Unicode chuẩn để Regex đọc chính xác
        /// </summary>
        public static string ToUnicode(string rawText, TextStyleTableRecord style = null)
        {
            if (string.IsNullOrEmpty(rawText)) return "";

            int enc = DetectEncoding(style, rawText);
            if (enc == 2)
            {
                var sb = new StringBuilder(rawText.Length);
                foreach (char c in rawText)
                {
                    int idx = Tcvn3Chars.IndexOf(c);
                    sb.Append(idx >= 0 && idx < UnicodeFromTcvn3.Length ? UnicodeFromTcvn3[idx] : c);
                }
                return sb.ToString();
            }

            if (enc == 3)
            {
                return rawText
                    .Replace("daàm", "dầm").Replace("DAÀM", "DẦM").Replace("Daàm", "Dầm")
                    .Replace("coät", "cột").Replace("COÄT", "CỘT").Replace("Coät", "Cột")
                    .Replace("vaùch", "vách").Replace("VAÙCH", "VÁCH")
                    .Replace("maët caét", "mặt cắt").Replace("MAËT CAÉT", "MẶT CẮT")
                    .Replace("tyû leä", "tỷ lệ").Replace("TYÛ LEÄ", "TỶ LỆ").Replace("TL:", "TL:")
                    .Replace("Ñ", "Đ").Replace("ñ", "đ");
            }

            return rawText;
        }

        public static string Convert(string text, int targetEncoding)
        {
            if (string.IsNullOrEmpty(text)) return text;

            if (targetEncoding == 2)
            {
                return text.Replace("CHI TIẾT DẦM - CỘT", "CHI TI\u00d5T D\u00c7M - C\u00e9T")
                           .Replace("CHI TIẾT DẦM", "CHI TI\u00d5T D\u00c7M")
                           .Replace("CHI TIẾT CỘT", "CHI TI\u00d5T C\u00e9T")
                           .Replace("CHI TIẾT VÁCH", "CHI TI\u00d5T V\u00b8CH")
                           .Replace("CHI TIẾT SÀN", "CHI TI\u00d5T S\u00b5N")
                           .Replace("CHI TIẾT MÓNG", "CHI TI\u00d5T M\u00e3NG")
                           .Replace("CHI TIẾT KẾT CẤU", "CHI TI\u00d5T K\u00d5T C\u00caU");
            }

            if (targetEncoding == 3)
            {
                return text.Replace("CHI TIẾT DẦM - CỘT", "CHI TIEÁT DAÀM - COÄT")
                           .Replace("CHI TIẾT DẦM", "CHI TIEÁT DAÀM")
                           .Replace("CHI TIẾT CỘT", "CHI TIEÁT COÄT")
                           .Replace("CHI TIẾT VÁCH", "CHI TIEÁT VAÙCH")
                           .Replace("CHI TIẾT SÀN", "CHI TIEÁT SAØN")
                           .Replace("CHI TIẾT MÓNG", "CHI TIEÁT MOÙNG")
                           .Replace("CHI TIẾT KẾT CẤU", "CHI TIEÁT KEÁT CAÁU");
            }

            return text;
        }
    }
}