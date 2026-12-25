using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

namespace StructuralLayoutEngine
{
    public static class UniversalViewReader
    {
        private static readonly HashSet<double> ValidScales = new HashSet<double>
        {
            5, 10, 15, 20, 25, 30, 40, 50, 60, 75, 100, 125, 150, 200, 250, 300, 500
        };

        // Mẫu nhận diện ký hiệu mặt cắt: 1-1, 2-2, A-A, MC 1-1, MẶT CẮT 2-2...
        private static readonly Regex SectionLabelRegex = new Regex(
            @"^\s*(?:MẶT\s*CẮT|MAT\s*CAT|MC|SECTION|SEC)?\s*([0-9]{1,2}|[A-Z])\s*[-–—]\s*\1\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Mẫu nhận diện tỷ lệ từ Text: TL: 1/50, TL 1:25, TỶ LỆ: 1/100...
        private static readonly Regex ScaleTextRegex = new Regex(
            @"(?:TL|TỶ\s*LỆ|TY\s*LE|TI\s*LE|SCALE)\s*[:=]?\s*1\s*[/:\-]\s*([0-9]{1,3}(?:\.[0-9]+)?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Đọc danh sách Polyline khung bao (hỗ trợ cả XData chuẩn, XData tool khác và Khung trơn không XData)
        /// </summary>
        public static List<ViewBoundInfo> ReadViewsFromPolylines(
            Editor ed, Database db, Transaction tr, IEnumerable<ObjectId> polyIds, LayoutConfig config)
        {
            var results = new List<ViewBoundInfo>();
            var unresolvedSections = new List<(ViewBoundInfo View, string SecToken)>();
            var parentMarkers = new Dictionary<ViewBoundInfo, HashSet<string>>();

            Regex structNameRegex = BuildStructuralNameRegex(config);

            foreach (ObjectId id in polyIds)
            {
                Polyline pl = tr.GetObject(id, OpenMode.ForRead) as Polyline;
                if (pl == null) continue;

                Extents3d ext;
                try { ext = pl.GeometricExtents; }
                catch { continue; }

                double w = ext.MaxPoint.X - ext.MinPoint.X;
                double h = ext.MaxPoint.Y - ext.MinPoint.Y;
                if (w < 10.0 || h < 10.0) continue;

                var info = new ViewBoundInfo
                {
                    PolyId = pl.ObjectId,
                    OriginalExtents = ext
                };
                for (int i = 0; i < pl.NumberOfVertices; i++)
                    info.PolyPoints.Add(pl.GetPoint3dAt(i));

                // 1. Đọc XData chuẩn LAYOUT_TOOL_DATA
                bool resolvedByNative = TryReadNativeXData(pl, info);
                if (resolvedByNative && !info.ViewName.Equals("VIEW", StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(info);
                    continue;
                }

                // 2. Đọc XData phần mềm khác
                bool hasForeignName = TrySniffForeignXData(pl, structNameRegex, info, out string foreignSecToken);

                // 3. Quét Text / Block / Dim bên trong khung
                ScanInsideContext(ed, tr, info, config, structNameRegex,
                    out string scannedMainName,
                    out string scannedSecToken,
                    out double? scannedScale,
                    out HashSet<string> cutMarkersInView);

                if (scannedScale.HasValue && (!resolvedByNative || Math.Abs(info.SourceScale - 50.0) < 0.01))
                {
                    info.SourceScale = scannedScale.Value;
                }

                if (hasForeignName && !string.IsNullOrEmpty(info.ViewName) && info.ViewName != "VIEW")
                {
                    if (!string.IsNullOrEmpty(foreignSecToken)) info.Priority = "B";
                    results.Add(info);
                    if (info.Priority == "A") parentMarkers[info] = cutMarkersInView;
                    continue;
                }

                if (!string.IsNullOrEmpty(scannedMainName))
                {
                    info.ViewName = scannedMainName;
                    info.Priority = "A";
                    results.Add(info);
                    parentMarkers[info] = cutMarkersInView;
                }
                else if (!string.IsNullOrEmpty(scannedSecToken) || !string.IsNullOrEmpty(foreignSecToken))
                {
                    string token = !string.IsNullOrEmpty(scannedSecToken) ? scannedSecToken : foreignSecToken;
                    info.Priority = "B";
                    info.ViewName = "";
                    results.Add(info);
                    unresolvedSections.Add((info, token));
                }
                else
                {
                    double aspect = info.Width / Math.Max(1.0, info.Height);
                    if (aspect < 2.2)
                    {
                        info.Priority = "B";
                        info.ViewName = "";
                        results.Add(info);
                        unresolvedSections.Add((info, ""));
                    }
                    else
                    {
                        if (string.IsNullOrEmpty(info.ViewName) || info.ViewName == "VIEW")
                            info.ViewName = $"VIEW_{results.Count + 1:00}";
                        info.Priority = "A";
                        results.Add(info);
                        parentMarkers[info] = cutMarkersInView;
                    }
                }
            }

            // Ghép mặt cắt con vào đúng dầm/cột mẹ
            LinkOrphanSectionsToParents(results, unresolvedSections, parentMarkers);

            return results;
        }

        /// <summary>
        /// THUẬT TOÁN GOM CỤM THÔNG MINH THẾ HỆ 2:
        /// - Tách riêng khung mặt cắt có sẵn (không bị dính chùm 4-8 mặt cắt và không dính lên chữ tiêu đề dầm)
        /// - Chặn ranh giới đáy chữ tiêu đề dầm (tách dứt khoát Thân dầm dọc và Hàng mặt cắt bên dưới)
        /// - Tự hút chữ "1-1", "2-2" hoặc tên dầm bị rơi xa vào khung hình vẽ, tuyệt đối không khoanh khung riêng cho chữ lẻ / rác lẻ
        /// </summary>
        public static List<Extents3d> ClusterRawEntities(Transaction tr, IEnumerable<ObjectId> entityIds, double mergeGap)
        {
            LayoutConfig cfg = LayoutConfig.Load();
            Regex structRegex = BuildStructuralNameRegex(cfg);

            var rawItems = new List<RawEntityItem>();

            foreach (ObjectId id in entityIds)
            {
                Entity ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                if (ent == null) continue;
                if (ent.Layer.Equals("Khungbao_NoPrint", StringComparison.OrdinalIgnoreCase) ||
                    ent.Layer.Equals("SXBV_PhanCach", StringComparison.OrdinalIgnoreCase))
                    continue;

                Extents3d ext;
                try { ext = ent.GeometricExtents; }
                catch { continue; }

                double w = ext.MaxPoint.X - ext.MinPoint.X;
                double h = ext.MaxPoint.Y - ext.MinPoint.Y;
                if (w > 60000 || h > 60000 || (w < 1.0 && h < 1.0)) continue;

                // Bỏ qua các đường thẳng gióng ngang trang trí đơn độc hoặc thanh quét rác quá mảnh (rộng hoặc cao = 0 mà đứng trơ trọi)
                var item = new RawEntityItem
                {
                    Id = id,
                    Ent = ent,
                    Box = ext,
                    Width = w,
                    Height = h
                };

                // Kiểm tra xem có phải là Text / MText / Block Tiêu đề không
                string extractedText = ExtractSingleEntityText(tr, ent);
                if (!string.IsNullOrWhiteSpace(extractedText))
                {
                    item.IsTextOrLabel = true;
                    item.CleanText = extractedText;

                    if (SectionLabelRegex.IsMatch(extractedText))
                    {
                        item.IsSectionTitle = true; // Chữ "1-1", "2-2"
                    }
                    else if (!IsRebarOrElevationNote(extractedText) && structRegex.IsMatch(extractedText))
                    {
                        // Là tiêu đề dầm chính nếu có kèm "(SL=", "L=" hoặc chữ cao / dài
                        if (extractedText.IndexOf("SL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            extractedText.IndexOf("L=", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            extractedText.Length >= 4)
                        {
                            item.IsMainBeamTitle = true;
                        }
                    }
                }

                // Kiểm tra xem có phải là ô khung chữ nhật bao sẵn quanh mặt cắt của phần mềm khác không
                if (ent is Polyline pl && IsPreDrawnSectionBox(pl, w, h))
                {
                    item.IsPreDrawnSectionFrame = true;
                }

                rawItems.Add(item);
            }

            if (rawItems.Count == 0) return new List<Extents3d>();

            // -----------------------------------------------------------------
            // BƯỚC 1: TÁCH CÁC Ô MẶT CẮT ĐÃ CÓ KHUNG VIỀN XÁM BAO SẴN
            // (Mỗi ô viền xám là 1 mặt cắt độc lập, hút toàn bộ nét vẽ nằm lọt bên trong nó, không gộp sang ô cạnh!)
            // -----------------------------------------------------------------
            var preDrawnFrames = rawItems
                .Where(x => x.IsPreDrawnSectionFrame)
                .ToList();

            // Loại bỏ các hình chữ nhật nhỏ nằm lọt bên trong ô khung khác (ví dụ cốt đai chữ nhật 200x500 nằm trong ô khung xám 1500x2000)
            preDrawnFrames = preDrawnFrames
                .Where(f => !preDrawnFrames.Any(other => other.Id != f.Id && IsBoxInside(f.Box, other.Box, 15.0)))
                .ToList();

            var finalClusters = new List<ClusterGroup>();
            var consumedIds = new HashSet<ObjectId>();

            foreach (var frame in preDrawnFrames)
            {
                // Kiểm tra bên trong ô chữ nhật này phải có ít nhất vài đối tượng (cốt thép, dim, text) thì mới đúng là khung mặt cắt
                var insideItems = rawItems
                    .Where(x => x.Id != frame.Id && !consumedIds.Contains(x.Id) && IsPointOrBoxInside(x.Box, frame.Box, 40.0))
                    .ToList();

                if (insideItems.Count >= 3)
                {
                    consumedIds.Add(frame.Id);
                    // Tính hộp bao ôm sát nội dung thực bên trong (bỏ viền hộp xám thừa để khung tím gọn đẹp như mặt cắt 1)
                    Extents3d tightBox = insideItems[0].Box;
                    for (int k = 1; k < insideItems.Count; k++)
                        tightBox.AddExtents(insideItems[k].Box);

                    foreach (var ins in insideItems)
                        consumedIds.Add(ins.Id);

                    finalClusters.Add(new ClusterGroup
                    {
                        Box = tightBox,
                        EntityCount = insideItems.Count,
                        HasDimensionOrStruct = true,
                        IsLockedSection = true
                    });
                }
            }

            // -----------------------------------------------------------------
            // BƯỚC 2: TÁCH CÁC NHÃN CHỮ ("1-1", "2-2", "D1X-1...") RA ĐỂ GHÉP SAU
            // (Ngăn chặn chữ tiêu đề làm cầu nối dính Thân dầm dọc với Hàng mặt cắt bên dưới,
            //  và ngăn chữ "1-1" tự biến thành 1 khung bao tí hon!)
            // -----------------------------------------------------------------
            var standaloneLabels = rawItems
                .Where(x => !consumedIds.Contains(x.Id) && (x.IsSectionTitle || x.IsMainBeamTitle))
                .ToList();

            foreach (var lbl in standaloneLabels)
                consumedIds.Add(lbl.Id);

            // Danh sách toạ độ Y của các chữ Tiêu đề dầm chính -> Dùng làm "Rào chắn ngang" không cho gộp xuyên qua
            var titleBarrierYs = standaloneLabels
                .Where(x => x.IsMainBeamTitle)
                .Select(x => (
                    MinX: x.Box.MinPoint.X - 500.0,
                    MaxX: x.Box.MaxPoint.X + 15000.0,
                    BarrierY: (x.Box.MinPoint.Y + x.Box.MaxPoint.Y) / 2.0))
                .ToList();

            // -----------------------------------------------------------------
            // BƯỚC 3: GOM CỤM HÌNH HỌC CHO CÁC THÂN DẦM DỌC & MẶT CẮT CHƯA CÓ KHUNG XÁM
            // -----------------------------------------------------------------
            var geomGroups = new List<ClusterGroup>();
            foreach (var item in rawItems)
            {
                if (consumedIds.Contains(item.Id)) continue;

                // Bỏ qua các đường thẳng ngang mảnh dài lơ lửng trên đỉnh dầm (chiều cao ~ 0) hoặc vạch dọc đặc lẻ loi bên lề
                if (item.Ent is Line ln && item.Height < 2.0 && item.Width > 1500.0) continue;

                geomGroups.Add(new ClusterGroup
                {
                    Box = item.Box,
                    EntityCount = 1,
                    HasDimensionOrStruct = (item.Ent is Dimension) || (item.Ent is BlockReference) || !item.IsTextOrLabel
                });
            }

            // Gộp các nét vẽ gần nhau nhưng KHÔNG ĐƯỢC vượt qua rào chắn ngang của Tiêu đề dầm
            double effectiveGap = Math.Min(mergeGap, 220.0);
            bool merged = true;
            while (merged)
            {
                merged = false;
                for (int i = 0; i < geomGroups.Count; i++)
                {
                    for (int j = i + 1; j < geomGroups.Count; j++)
                    {
                        if (CanMergeSafely(geomGroups[i].Box, geomGroups[j].Box, effectiveGap, titleBarrierYs))
                        {
                            Extents3d comb = geomGroups[i].Box;
                            comb.AddExtents(geomGroups[j].Box);
                            geomGroups[i].Box = comb;
                            geomGroups[i].EntityCount += geomGroups[j].EntityCount;
                            geomGroups[i].HasDimensionOrStruct |= geomGroups[j].HasDimensionOrStruct;
                            geomGroups.RemoveAt(j);
                            j--;
                            merged = true;
                        }
                    }
                }
            }

            // Lọc bỏ các cụm rác ngoài lề (ví dụ: vạch vàng đơn lẻ bên trái chỉ có 1-2 đối tượng, không có Dim/chi tiết, hoặc kích thước quá bé)
            geomGroups = geomGroups
                .Where(g =>
                {
                    double gw = g.Box.MaxPoint.X - g.Box.MinPoint.X;
                    double gh = g.Box.MaxPoint.Y - g.Box.MinPoint.Y;
                    // Một mặt cắt hoặc thân dầm thật sự phải có từ 5 đối tượng trở lên và cả 2 chiều Rộng, Cao đều >= 300mm
                    return g.EntityCount >= 5 && gw >= 300.0 && gh >= 300.0;
                })
                .ToList();

            finalClusters.AddRange(geomGroups);

            // -----------------------------------------------------------------
            // BƯỚC 4: HÚT CÁC NHÃN TIÊU ĐỀ ("D1X-1...", "1-1", "2-2") VÀO ĐÚNG CỤM HÌNH VẼ PHÍA TRÊN NÓ
            // -----------------------------------------------------------------
            foreach (var lbl in standaloneLabels)
            {
                double lx = (lbl.Box.MinPoint.X + lbl.Box.MaxPoint.X) / 2.0;
                double ly = (lbl.Box.MinPoint.Y + lbl.Box.MaxPoint.Y) / 2.0;

                ClusterGroup bestTarget = null;
                double bestDist = double.MaxValue;

                foreach (var grp in finalClusters)
                {
                    // Tiêu đề dầm chính chỉ gắn vào Thân dầm chính (không gắn vào ô mặt cắt nhỏ)
                    double gw = grp.Box.MaxPoint.X - grp.Box.MinPoint.X;
                    double gh = grp.Box.MaxPoint.Y - grp.Box.MinPoint.Y;
                    if (lbl.IsMainBeamTitle && grp.IsLockedSection) continue;
                    if (lbl.IsSectionTitle && (gw / Math.Max(1.0, gh) > 2.5)) continue;

                    // Chữ nhãn thường nằm bên trong hoặc ngay bên dưới đáy cụm hình vẽ (tối đa 800mm)
                    bool withinX = lx >= (grp.Box.MinPoint.X - 250.0) && lx <= (grp.Box.MaxPoint.X + 250.0);
                    double verticalGapBelow = grp.Box.MinPoint.Y - lbl.Box.MaxPoint.Y; // > 0 nếu chữ nằm dưới đáy hình

                    if (withinX && verticalGapBelow >= -gh && verticalGapBelow <= 850.0)
                    {
                        double dist = Math.Abs(verticalGapBelow);
                        if (dist < bestDist)
                        {
                            bestDist = dist;
                            bestTarget = grp;
                        }
                    }
                }

                if (bestTarget != null)
                {
                    Extents3d expanded = bestTarget.Box;
                    expanded.AddExtents(lbl.Box);
                    bestTarget.Box = expanded;
                }
            }

            return finalClusters
                .Select(c => c.Box)
                .OrderByDescending(b => b.MaxPoint.Y)
                .ThenBy(b => b.MinPoint.X)
                .ToList();
        }

        /// <summary>
        /// GHÉP ĐÔI MẶT CẮT CON -> DẦM MẸ:
        /// Tuân thủ tuyệt đối quy luật bản vẽ: Mặt cắt con chỉ nhận Dầm mẹ nằm PHÍA TRÊN nó hoặc BÊN TRÁI CÙNG HÀNG!
        /// </summary>
        private static void LinkOrphanSectionsToParents(
            List<ViewBoundInfo> allViews,
            List<(ViewBoundInfo View, string SecToken)> orphans,
            Dictionary<ViewBoundInfo, HashSet<string>> parentMarkers)
        {
            if (orphans.Count == 0) return;

            var parents = allViews
                .Where(v => v.Priority.Equals("A", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v.ViewName))
                .ToList();

            if (parents.Count == 0)
            {
                int idx = 1;
                foreach (var orp in orphans)
                {
                    orp.View.ViewName = $"MC_{idx++:00}";
                    orp.View.Priority = "A";
                }
                return;
            }

            foreach (var (secView, secToken) in orphans)
            {
                double secCx = (secView.OriginalExtents.MinPoint.X + secView.OriginalExtents.MaxPoint.X) / 2.0;
                double secCy = (secView.OriginalExtents.MinPoint.Y + secView.OriginalExtents.MaxPoint.Y) / 2.0;

                ViewBoundInfo bestParent = null;
                double bestCost = double.MaxValue;

                foreach (var p in parents)
                {
                    Extents3d pExt = p.OriginalExtents;
                    double pCy = (pExt.MinPoint.Y + pExt.MaxPoint.Y) / 2.0;

                    // 1. Mặt cắt đặt ngang bên phải cùng hàng với dầm mẹ
                    bool isSameRowRight = secCx > pExt.MaxPoint.X - 100.0 &&
                                          secCy <= (pExt.MaxPoint.Y + p.Height * 0.4) &&
                                          secCy >= (pExt.MinPoint.Y - p.Height * 0.4);

                    // 2. Mặt cắt đặt ngay phía dưới bụng dầm mẹ (tâm mặt cắt PHẢI thấp hơn đáy hoặc tâm dầm mẹ)
                    bool isBelowParent = secCy < pExt.MinPoint.Y + (p.Height * 0.25) &&
                                         secCx >= (pExt.MinPoint.X - 800.0) &&
                                         secCx <= (pExt.MaxPoint.X + 2500.0);

                    // LOẠI BỎ NGAY những dầm nằm ở tầng dưới (pCy < secCy - 0.4*Height): Mặt cắt của dầm trên không bao giờ nhận dầm dưới làm mẹ!
                    if (!isSameRowRight && !isBelowParent) continue;

                    double dy = isBelowParent ? Math.Max(0, pExt.MinPoint.Y - secView.OriginalExtents.MaxPoint.Y) : 0;
                    double dx = isSameRowRight ? Math.Max(0, secView.OriginalExtents.MinPoint.X - pExt.MaxPoint.X) :
                                Math.Max(0, Math.Max(pExt.MinPoint.X - secCx, secCx - pExt.MaxPoint.X));

                    // Phạt khoảng cách theo phương đứng Y chặt chẽ để luôn chọn đúng cây dầm ngay sát phía trên nó nhất
                    double cost = isSameRowRight ? (dx * 0.6) : (dy * 1.5 + dx * 0.5);

                    if (!string.IsNullOrEmpty(secToken) &&
                        parentMarkers.TryGetValue(p, out var markers) &&
                        markers.Contains(secToken))
                    {
                        cost *= 0.8;
                    }

                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestParent = p;
                    }
                }

                // Fallback an toàn nếu bản vẽ xếp lệch hẳn khỏi biên X: vẫn chỉ lấy dầm mẹ nằm PHÍA TRÊN gần nhất
                if (bestParent == null)
                {
                    bestParent = parents
                        .Where(p => p.OriginalExtents.MinPoint.Y >= secCy - 200.0)
                        .OrderBy(p => p.OriginalExtents.MinPoint.Y - secCy)
                        .FirstOrDefault() ?? parents[0];
                }

                secView.ViewName = bestParent.ViewName;
                secView.Priority = "B";
            }
        }

        #region Helper Classes & Methods for Smart Clustering

        private class RawEntityItem
        {
            public ObjectId Id;
            public Entity Ent;
            public Extents3d Box;
            public double Width;
            public double Height;
            public bool IsTextOrLabel;
            public string CleanText;
            public bool IsMainBeamTitle;
            public bool IsSectionTitle;
            public bool IsPreDrawnSectionFrame;
        }

        private class ClusterGroup
        {
            public Extents3d Box;
            public int EntityCount;
            public bool HasDimensionOrStruct;
            public bool IsLockedSection;
        }

        private static string ExtractSingleEntityText(Transaction tr, Entity ent)
        {
            if (ent is DBText dt)
            {
                var ts = tr.GetObject(dt.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                return CleanControlCodes(EncodingConverter.ToUnicode(dt.TextString, ts));
            }
            if (ent is MText mt)
            {
                var ts = tr.GetObject(mt.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                return CleanControlCodes(EncodingConverter.ToUnicode(mt.Contents, ts));
            }
            if (ent is BlockReference blk && blk.AttributeCollection.Count > 0)
            {
                var parts = new List<string>();
                foreach (ObjectId attId in blk.AttributeCollection)
                {
                    if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att)
                    {
                        var ts = tr.GetObject(att.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                        parts.Add(CleanControlCodes(EncodingConverter.ToUnicode(att.TextString, ts)));
                    }
                }
                return string.Join(" ", parts).Trim();
            }
            return null;
        }

        private static bool IsPreDrawnSectionBox(Polyline pl, double w, double h)
        {
            // Khung viền bao sẵn quanh 1 mặt cắt thường là hình chữ nhật 4-5 đỉnh, kích thước vừa phải (700..4000mm), tỷ lệ gần vuông/đứng
            if (pl.NumberOfVertices < 4 || pl.NumberOfVertices > 6) return false;
            bool isClosedRect = pl.Closed || (pl.GetPoint2dAt(0).GetDistanceTo(pl.GetPoint2dAt(pl.NumberOfVertices - 1)) < 5.0);
            if (!isClosedRect) return false;

            double aspect = w / Math.Max(1.0, h);
            return (w >= 700.0 && w <= 4500.0 && h >= 800.0 && h <= 5000.0 && aspect >= 0.35 && aspect <= 1.8);
        }

        private static bool IsBoxInside(Extents3d inner, Extents3d outer, double tol)
        {
            return inner.MinPoint.X >= outer.MinPoint.X - tol &&
                   inner.MaxPoint.X <= outer.MaxPoint.X + tol &&
                   inner.MinPoint.Y >= outer.MinPoint.Y - tol &&
                   inner.MaxPoint.Y <= outer.MaxPoint.Y + tol &&
                   ((outer.MaxPoint.X - outer.MinPoint.X) > (inner.MaxPoint.X - inner.MinPoint.X) + 30.0 ||
                    (outer.MaxPoint.Y - outer.MinPoint.Y) > (inner.MaxPoint.Y - inner.MinPoint.Y) + 30.0);
        }

        private static bool IsPointOrBoxInside(Extents3d item, Extents3d frame, double tol)
        {
            double cx = (item.MinPoint.X + item.MaxPoint.X) / 2.0;
            double cy = (item.MinPoint.Y + item.MaxPoint.Y) / 2.0;
            return cx >= frame.MinPoint.X - tol && cx <= frame.MaxPoint.X + tol &&
                   cy >= frame.MinPoint.Y - tol && cy <= frame.MaxPoint.Y + tol;
        }

        private static bool CanMergeSafely(
            Extents3d a, Extents3d b, double gap,
            List<(double MinX, double MaxX, double BarrierY)> barriers)
        {
            // Kiểm tra khoảng cách hộp bao (cho phép phương ngang X gần hơn phương đứng Y một chút để tránh dính tầng trên-dưới)
            double gapX = gap;
            double gapY = Math.Min(gap, 160.0);

            bool closeEnough = !(a.MaxPoint.X + gapX < b.MinPoint.X ||
                                 b.MaxPoint.X + gapX < a.MinPoint.X ||
                                 a.MaxPoint.Y + gapY < b.MinPoint.Y ||
                                 b.MaxPoint.Y + gapY < a.MinPoint.Y);
            if (!closeEnough) return false;

            // Kiểm tra xem việc gộp A và B có băng cắt qua "Rào chắn ngang" của chữ Tiêu đề dầm chính không
            double combMinY = Math.Min(a.MinPoint.Y, b.MinPoint.Y);
            double combMaxY = Math.Max(a.MaxPoint.Y, b.MaxPoint.Y);
            double combMinX = Math.Min(a.MinPoint.X, b.MinPoint.X);
            double combMaxX = Math.Max(a.MaxPoint.X, b.MaxPoint.X);

            foreach (var bar in barriers)
            {
                bool overlapX = !(combMaxX < bar.MinX || combMinX > bar.MaxX);
                if (overlapX && combMaxY > bar.BarrierY + 80.0 && combMinY < bar.BarrierY - 80.0)
                {
                    return false; // Cấm gộp xuyên qua dòng tiêu đề dầm!
                }
            }

            return true;
        }

        #endregion

        #region XData & Context Scanning Methods

        private static bool TryReadNativeXData(Polyline pl, ViewBoundInfo info)
        {
            ResultBuffer rb = pl.GetXDataForApplication("LAYOUT_TOOL_DATA");
            if (rb == null) return false;

            var list = rb.AsArray();
            var strings = list.Where(t => t.TypeCode == (short)DxfCode.ExtendedDataAsciiString)
                              .Select(t => (string)t.Value).ToList();
            var reals = list.Where(t => t.TypeCode == (short)DxfCode.ExtendedDataReal)
                            .Select(t => (double)t.Value).ToList();

            if (strings.Count == 0) return false;

            info.ViewName = strings[0];
            if (reals.Count > 0 && reals[0] > 0) info.SourceScale = reals[0];
            if (strings.Count > 1 && !string.IsNullOrWhiteSpace(strings[1])) info.Priority = strings[1].ToUpper();
            return true;
        }

        private static bool TrySniffForeignXData(Polyline pl, Regex structNameRegex, ViewBoundInfo info, out string secToken)
        {
            secToken = null;
            ResultBuffer allXData = pl.XData;
            if (allXData == null) return false;

            string currentApp = "";
            string foundStructName = null;
            string foundPrio = null;
            double? foundScale = null;

            foreach (TypedValue tv in allXData.AsArray())
            {
                if (tv.TypeCode == (short)DxfCode.ExtendedDataRegAppName)
                {
                    currentApp = (tv.Value?.ToString() ?? "").ToUpperInvariant();
                    continue;
                }
                if (currentApp == "LAYOUT_TOOL_DATA" || currentApp == "ACAD") continue;

                if (tv.TypeCode == (short)DxfCode.ExtendedDataAsciiString && tv.Value != null)
                {
                    string s = CleanControlCodes(tv.Value.ToString());
                    if (string.IsNullOrWhiteSpace(s)) continue;

                    if (s.Equals("A", StringComparison.OrdinalIgnoreCase) || s.Equals("MAIN", StringComparison.OrdinalIgnoreCase))
                    {
                        foundPrio = "A"; continue;
                    }
                    if (s.Equals("B", StringComparison.OrdinalIgnoreCase) || s.Equals("SUB", StringComparison.OrdinalIgnoreCase) || s.Equals("SEC", StringComparison.OrdinalIgnoreCase))
                    {
                        foundPrio = "B"; continue;
                    }

                    var secMatch = SectionLabelRegex.Match(s);
                    if (secMatch.Success)
                    {
                        secToken = secMatch.Groups[1].Value.ToUpperInvariant();
                        continue;
                    }

                    var scMatch = ScaleTextRegex.Match(s);
                    if (scMatch.Success && double.TryParse(scMatch.Groups[1].Value, out double scVal) && ValidScales.Contains(scVal))
                    {
                        foundScale = scVal; continue;
                    }
                    if (double.TryParse(s, out double directNum) && ValidScales.Contains(directNum))
                    {
                        if (!foundScale.HasValue) foundScale = directNum;
                        continue;
                    }

                    var nameMatch = structNameRegex.Match(s);
                    if (nameMatch.Success && foundStructName == null)
                    {
                        foundStructName = nameMatch.Groups[1].Value.ToUpperInvariant();
                    }
                }
                else if ((tv.TypeCode == (short)DxfCode.ExtendedDataReal ||
                          tv.TypeCode == (short)DxfCode.ExtendedDataInteger16 ||
                          tv.TypeCode == (short)DxfCode.ExtendedDataInteger32) && tv.Value != null)
                {
                    if (double.TryParse(tv.Value.ToString(), out double num))
                    {
                        double rounded = Math.Round(num);
                        if (ValidScales.Contains(rounded) && !foundScale.HasValue)
                            foundScale = rounded;
                    }
                }
            }

            if (foundScale.HasValue) info.SourceScale = foundScale.Value;
            if (!string.IsNullOrEmpty(foundPrio)) info.Priority = foundPrio;

            if (!string.IsNullOrEmpty(foundStructName))
            {
                info.ViewName = foundStructName;
                if (string.IsNullOrEmpty(foundPrio))
                    info.Priority = !string.IsNullOrEmpty(secToken) ? "B" : "A";
                return true;
            }

            return false;
        }

        private static void ScanInsideContext(
            Editor ed, Transaction tr, ViewBoundInfo info, LayoutConfig config, Regex structNameRegex,
            out string mainName, out string secToken, out double? detectedScale, out HashSet<string> cutMarkers)
        {
            mainName = null;
            secToken = null;
            detectedScale = null;
            cutMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            PromptSelectionResult pSel = ed.SelectCrossingPolygon(info.PolyPoints);
            if (pSel.Status != PromptStatus.OK || pSel.Value == null) return;

            double? explicitTextScale = null;
            var dimScales = new List<double>();
            var nameCandidates = new List<(string Name, double Score)>();

            bool isBeamTextMode = (config.BeamBlockName ?? "").StartsWith("TEXT:", StringComparison.OrdinalIgnoreCase);
            string prefBeamLayer = isBeamTextMode ? config.BeamBlockName.Substring(5) : "";

            bool isColTextMode = (config.ColumnBlockName ?? "").StartsWith("TEXT:", StringComparison.OrdinalIgnoreCase);
            string prefColLayer = isColTextMode ? config.ColumnBlockName.Substring(5) : "";

            foreach (SelectedObject so in pSel.Value)
            {
                if (so == null || so.ObjectId == info.PolyId) continue;
                Entity ent = tr.GetObject(so.ObjectId, OpenMode.ForRead) as Entity;
                if (ent == null) continue;

                if (ent is Dimension dim)
                {
                    double ds = dim.Dimscale;
                    if (ds <= 0.001)
                    {
                        var dimStyle = tr.GetObject(dim.DimensionStyle, OpenMode.ForRead) as DimStyleTableRecord;
                        if (dimStyle != null && dimStyle.Dimscale > 0) ds = dimStyle.Dimscale;
                    }
                    if (ds > 0.5) dimScales.Add(Math.Round(ds));
                    continue;
                }

                var extractedTexts = new List<(string Text, double Height, Point3d Pos, bool IsPreferredSource)>();

                if (ent is DBText dbTxt)
                {
                    var ts = tr.GetObject(dbTxt.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                    string uni = CleanControlCodes(EncodingConverter.ToUnicode(dbTxt.TextString, ts));
                    bool isPref = (!string.IsNullOrEmpty(prefBeamLayer) && dbTxt.Layer.Equals(prefBeamLayer, StringComparison.OrdinalIgnoreCase))
                               || (!string.IsNullOrEmpty(prefColLayer) && dbTxt.Layer.Equals(prefColLayer, StringComparison.OrdinalIgnoreCase));
                    extractedTexts.Add((uni, dbTxt.Height, dbTxt.Position, isPref));
                }
                else if (ent is MText mTxt)
                {
                    var ts = tr.GetObject(mTxt.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                    string uni = CleanControlCodes(EncodingConverter.ToUnicode(mTxt.Contents, ts));
                    bool isPref = (!string.IsNullOrEmpty(prefBeamLayer) && mTxt.Layer.Equals(prefBeamLayer, StringComparison.OrdinalIgnoreCase))
                               || (!string.IsNullOrEmpty(prefColLayer) && mTxt.Layer.Equals(prefColLayer, StringComparison.OrdinalIgnoreCase));
                    extractedTexts.Add((uni, mTxt.TextHeight, mTxt.Location, isPref));
                }
                else if (ent is BlockReference blk && blk.AttributeCollection.Count > 0)
                {
                    string effName = blk.IsDynamicBlock
                        ? ((BlockTableRecord)tr.GetObject(blk.DynamicBlockTableRecord, OpenMode.ForRead)).Name
                        : blk.Name;

                    bool matchBlkCfg = (!string.IsNullOrEmpty(config.BeamBlockName) && config.BeamBlockName != "*" && effName.Equals(config.BeamBlockName, StringComparison.OrdinalIgnoreCase))
                                    || (!string.IsNullOrEmpty(config.ColumnBlockName) && config.ColumnBlockName != "*" && effName.Equals(config.ColumnBlockName, StringComparison.OrdinalIgnoreCase));

                    foreach (ObjectId attId in blk.AttributeCollection)
                    {
                        AttributeReference att = tr.GetObject(attId, OpenMode.ForRead) as AttributeReference;
                        if (att == null) continue;
                        var ts = tr.GetObject(att.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                        string uni = CleanControlCodes(EncodingConverter.ToUnicode(att.TextString, ts));

                        bool matchTag = matchBlkCfg && (
                            config.BeamTagName == "*" || att.Tag.Equals(config.BeamTagName, StringComparison.OrdinalIgnoreCase) ||
                            config.ColumnTagName == "*" || att.Tag.Equals(config.ColumnTagName, StringComparison.OrdinalIgnoreCase));

                        extractedTexts.Add((uni, att.Height, att.Position, matchTag || matchBlkCfg));
                    }
                }

                foreach (var item in extractedTexts)
                {
                    if (string.IsNullOrWhiteSpace(item.Text)) continue;

                    string[] lines = item.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (string line in lines)
                    {
                        string trimmed = line.Trim();

                        var scMatch = ScaleTextRegex.Match(trimmed);
                        if (scMatch.Success && double.TryParse(scMatch.Groups[1].Value, out double scVal) && scVal > 0)
                        {
                            explicitTextScale = scVal;
                        }

                        var secMatch = SectionLabelRegex.Match(trimmed);
                        if (secMatch.Success)
                        {
                            secToken = secMatch.Groups[1].Value.ToUpperInvariant();
                            continue;
                        }

                        if (Regex.IsMatch(trimmed, @"^([1-9]|[A-D])$"))
                        {
                            cutMarkers.Add(trimmed.ToUpperInvariant());
                            continue;
                        }

                        if (IsRebarOrElevationNote(trimmed)) continue;

                        var nameMatch = structNameRegex.Match(trimmed);
                        if (nameMatch.Success)
                        {
                            string candidate = nameMatch.Groups[1].Value.ToUpperInvariant();
                            double score = item.Height * 2.0;
                            if (item.IsPreferredSource) score += 1000.0;
                            if (trimmed.IndexOf("SL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                trimmed.IndexOf("L=", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                trimmed.IndexOf("DẦM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                trimmed.IndexOf("CỘT", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                score += 500.0;
                            }
                            double relY = (item.Pos.Y - info.OriginalExtents.MinPoint.Y) / Math.Max(1.0, info.Height);
                            if (relY < 0.38) score += 150.0;

                            nameCandidates.Add((candidate, score));
                        }
                    }
                }
            }

            if (nameCandidates.Count > 0)
                mainName = nameCandidates.OrderByDescending(c => c.Score).First().Name;

            if (explicitTextScale.HasValue)
                detectedScale = explicitTextScale.Value;
            else if (dimScales.Count > 0)
                detectedScale = dimScales.GroupBy(x => x).OrderByDescending(g => g.Count()).First().Key;
        }

        private static Regex BuildStructuralNameRegex(LayoutConfig config)
        {
            var prefixes = new List<string>();
            if (!string.IsNullOrWhiteSpace(config.BeamPrefixes))
                prefixes.AddRange(config.BeamPrefixes.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries));
            if (!string.IsNullOrWhiteSpace(config.ColumnPrefixes))
                prefixes.AddRange(config.ColumnPrefixes.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries));

            if (prefixes.Count == 0)
                prefixes.AddRange(new[] { "D", "DP", "DX", "DY", "C", "KC", "V" });

            var sorted = prefixes.Select(p => Regex.Escape(p.Trim()))
                                 .Distinct(StringComparer.OrdinalIgnoreCase)
                                 .OrderByDescending(p => p.Length);

            string prefixGroup = string.Join("|", sorted);
            string pattern = $@"(?i)\b(?:DẦM\s+|DAM\s+|CỘT\s+|COT\s+|VÁCH\s+|VACH\s+)?([0-9]*(?:{prefixGroup})[A-Z0-9]*[-_./]?[0-9]+[A-Z0-9]*(?:[-_/][0-9A-Z]+)*)\b";
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }

        private static bool IsRebarOrElevationNote(string text)
        {
            if (Regex.IsMatch(text, @"^[+-]?\d+[.,]\d{2,3}$")) return true;
            if (Regex.IsMatch(text, @"(?i)^\d*\s*[ØøΦdD]\s*\d+\s*([aA@/]\s*\d+)?")) return true;
            return false;
        }

        public static string CleanControlCodes(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = Regex.Replace(raw, @"\\P", "\n");
            s = Regex.Replace(s, @"\\[A-Za-z][^;]*;", "");
            s = s.Replace("{", "").Replace("}", "");
            string[] codes = { "%%u", "%%U", "%%o", "%%O", "%%c", "%%C", "%%d", "%%D", "%%p", "%%P" };
            foreach (var c in codes) s = s.Replace(c, "");
            return s.Trim();
        }

        #endregion
    }
}