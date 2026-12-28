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

        // Ký hiệu mặt cắt: 1-1, 2-2, A-A, MC 1-1, MẶT CẮT 2-2...
        private static readonly Regex SectionLabelRegex = new Regex(
            @"^\s*(?:MẶT\s*CẮT|MAT\s*CAT|MC|SECTION|SEC)?\s*([0-9]{1,2}|[A-Z])\s*[-–—]\s*\1\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Ký hiệu tỷ lệ từ Text: TL: 1/50, TL 1:25...
        private static readonly Regex ScaleTextRegex = new Regex(
            @"(?:TL|TỶ\s*LỆ|TY\s*LE|TI\s*LE|SCALE)\s*[:=]?\s*1\s*[/:\-]\s*([0-9]{1,3}(?:\.[0-9]+)?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private class CachedModelEntity
        {
            public ObjectId Id;
            public Entity Ent;
            public Extents3d Box;
            public Point3d Center;
            public double Width;
            public double Height;
        }

        /// <summary>
        /// Đọc danh sách Polyline khung bao bằng truy vấn không gian trực tiếp trong Database
        /// (Không phụ thuộc Zoom màn hình như SelectCrossingPolygon -> Chính xác 100%)
        /// </summary>
        public static List<ViewBoundInfo> ReadViewsFromPolylines(
            Editor ed, Database db, Transaction tr, IEnumerable<ObjectId> polyIds, LayoutConfig config)
        {
            var polyIdList = polyIds.Distinct().ToList();
            if (polyIdList.Count == 0) return new List<ViewBoundInfo>();

            var polyIdSet = new HashSet<ObjectId>(polyIdList);
            var results = new List<ViewBoundInfo>();
            var unresolvedSections = new List<(ViewBoundInfo View, string SecToken)>();
            var parentMarkers = new Dictionary<ViewBoundInfo, HashSet<string>>();

            Regex structNameRegex = BuildStructuralNameRegex(config);

            // Tính tổng vùng bao của tất cả các khung để cache 1 lần duy nhất các đối tượng ModelSpace liên quan
            Extents3d globalExt = new Extents3d();
            bool hasGlobal = false;
            var validPolys = new List<(Polyline Pl, Extents3d Ext)>();

            foreach (ObjectId id in polyIdList)
            {
                Polyline pl = tr.GetObject(id, OpenMode.ForRead) as Polyline;
                if (pl == null) continue;
                try
                {
                    Extents3d ext = pl.GeometricExtents;
                    if ((ext.MaxPoint.X - ext.MinPoint.X) < 10.0 || (ext.MaxPoint.Y - ext.MinPoint.Y) < 10.0)
                        continue;

                    validPolys.Add((pl, ext));
                    if (!hasGlobal) { globalExt = ext; hasGlobal = true; }
                    else globalExt.AddExtents(ext);
                }
                catch { }
            }

            if (validPolys.Count == 0) return results;

            // Nạp bộ đệm đối tượng trong vùng bản vẽ từ Database (miễn nhiễm 100% với lỗi khuất màn hình Zoom)
            List<CachedModelEntity> spatialPool = BuildDatabaseSpatialPool(db, tr, globalExt, polyIdSet);

            foreach (var (pl, ext) in validPolys)
            {
                var info = new ViewBoundInfo
                {
                    PolyId = pl.ObjectId,
                    OriginalExtents = ext
                };
                for (int i = 0; i < pl.NumberOfVertices; i++)
                    info.PolyPoints.Add(pl.GetPoint3dAt(i));

                // 1. Đọc XData chuẩn LAYOUT_TOOL_DATA (chỉ chấp nhận ngay nếu tên khác VIEW / VIEW_xx)
                bool resolvedByNative = TryReadNativeXData(pl, info);
                if (resolvedByNative &&
                    !info.ViewName.Equals("VIEW", StringComparison.OrdinalIgnoreCase) &&
                    !Regex.IsMatch(info.ViewName, @"^VIEW_\d+$", RegexOptions.IgnoreCase))
                {
                    results.Add(info);
                    continue;
                }

                // 2. Đọc XData phần mềm khác
                bool hasForeignName = TrySniffForeignXData(pl, structNameRegex, info, out string foreignSecToken);

                // 3. Quét trực tiếp các đối tượng Database nằm trong hộp bao Extents3d của khung
                ScanInsideDatabasePool(tr, info, spatialPool, config, structNameRegex,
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
                        info.ViewName = $"DAM_{results.Count(r => r.Priority == "A") + 1:00}";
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

        private static List<CachedModelEntity> BuildDatabaseSpatialPool(
            Database db, Transaction tr, Extents3d region, HashSet<ObjectId> excludeIds)
        {
            var pool = new List<CachedModelEntity>();
            BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            double minX = region.MinPoint.X - 500.0;
            double maxX = region.MaxPoint.X + 500.0;
            double minY = region.MinPoint.Y - 500.0;
            double maxY = region.MaxPoint.Y + 500.0;

            foreach (ObjectId id in ms)
            {
                if (excludeIds.Contains(id)) continue;
                if (!(tr.GetObject(id, OpenMode.ForRead) is Entity ent)) continue;
                if (!ent.Visible) continue;
                if (ent.Layer.Equals("Khungbao_NoPrint", StringComparison.OrdinalIgnoreCase) ||
                    ent.Layer.Equals("SXBV_PhanCach", StringComparison.OrdinalIgnoreCase))
                    continue;

                // Chỉ cần lấy Text, MText, BlockReference, Dimension để phân tích ngữ nghĩa cực nhanh
                if (!(ent is DBText || ent is MText || ent is BlockReference || ent is Dimension))
                    continue;

                try
                {
                    Extents3d ext = ent.GeometricExtents;
                    if (ext.MaxPoint.X < minX || ext.MinPoint.X > maxX ||
                        ext.MaxPoint.Y < minY || ext.MinPoint.Y > maxY)
                        continue;

                    pool.Add(new CachedModelEntity
                    {
                        Id = id,
                        Ent = ent,
                        Box = ext,
                        Center = new Point3d(
                            (ext.MinPoint.X + ext.MaxPoint.X) * 0.5,
                            (ext.MinPoint.Y + ext.MaxPoint.Y) * 0.5,
                            0),
                        Width = ext.MaxPoint.X - ext.MinPoint.X,
                        Height = ext.MaxPoint.Y - ext.MinPoint.Y
                    });
                }
                catch { }
            }

            return pool;
        }

        /// <summary>
        /// THUẬT TOÁN GOM CỤM THÔNG MINH THẾ HỆ 3:
        /// - Xuyên thấu cả khung lưới dính liền 4-8 mặt cắt (bỏ qua các khung bảng và vách chia bảng mảnh của phần mềm khác)
        /// - Tách riêng rạch ròi từng mặt cắt 1-1, 2-2...8-8
        /// - Hút chính xác 100% chữ tiêu đề D1X-1, D1X-2 vào đáy khung tím của Thân dầm dọc phía trên nó
        /// </summary>
        public static List<Extents3d> ClusterRawEntities(Transaction tr, IEnumerable<ObjectId> entityIds, double mergeGap)
        {
            LayoutConfig cfg = LayoutConfig.Load();
            Regex structRegex = BuildStructuralNameRegex(cfg);

            var rawItems = new List<RawEntityItem>();

            foreach (ObjectId id in entityIds)
            {
                Entity ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                if (ent == null || !ent.Visible) continue;
                if (ent.Layer.Equals("Khungbao_NoPrint", StringComparison.OrdinalIgnoreCase) ||
                    ent.Layer.Equals("SXBV_PhanCach", StringComparison.OrdinalIgnoreCase))
                    continue;

                Extents3d ext;
                try { ext = ent.GeometricExtents; }
                catch { continue; }

                double w = ext.MaxPoint.X - ext.MinPoint.X;
                double h = ext.MaxPoint.Y - ext.MinPoint.Y;
                if (w > 80000 || h > 80000 || (w < 1.0 && h < 1.0)) continue;

                var item = new RawEntityItem
                {
                    Id = id,
                    Ent = ent,
                    Box = ext,
                    Width = w,
                    Height = h
                };

                string extractedText = ExtractSingleEntityText(tr, ent);
                if (!string.IsNullOrWhiteSpace(extractedText))
                {
                    item.IsTextOrLabel = true;
                    item.CleanText = extractedText;

                    if (SectionLabelRegex.IsMatch(extractedText))
                    {
                        item.IsSectionTitle = true; // "1-1", "2-2", "3-3"...
                    }
                    else if (!IsRebarOrElevationNote(extractedText) && structRegex.IsMatch(extractedText))
                    {
                        if (extractedText.IndexOf("SL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            extractedText.IndexOf("L=", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            extractedText.IndexOf("L =", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            extractedText.Length >= 3)
                        {
                            item.IsMainBeamTitle = true; // "D1X-1 (SL=01, L=10m)"
                        }
                    }
                }

                rawItems.Add(item);
            }

            if (rawItems.Count == 0) return new List<Extents3d>();

            // -----------------------------------------------------------------
            // BƯỚC 1: PHÁT HIỆN & LOẠI BỎ KHUNG LƯỚI VIỀN XÁM BAO MẶT CẮT CỦA TOOL KHÁC
            // (Dù là 1 khung chữ nhật rời hay 1 khung băng dài chứa 4-8 mặt cắt + các vạch Line chia ô dọc)
            // -----------------------------------------------------------------
            var ignoredGridIds = new HashSet<ObjectId>();

            foreach (var item in rawItems)
            {
                if (item.IsTextOrLabel || item.Ent is Dimension || item.Ent is BlockReference) continue;

                // A. Hình chữ nhật Polyline bao ngoài 1 hoặc nhiều mặt cắt (bên trong có chứa chữ 1-1, 2-2...)
                if (item.Ent is Polyline pl && pl.NumberOfVertices >= 4 && item.Width >= 700.0 && item.Height >= 800.0)
                {
                    int secLabelsInside = rawItems.Count(x => x.IsSectionTitle && IsPointOrBoxInside(x.Box, item.Box, 50.0));
                    if (secLabelsInside >= 1)
                    {
                        ignoredGridIds.Add(item.Id);
                        continue;
                    }
                }

                // B. Các đường Line kẻ ngang/dọc chia bảng mặt cắt (đường thẳng thuần túy dài > 1200mm đóng vai trò khung bảng)
                if (item.Ent is Line)
                {
                    bool isPureHoriz = item.Height < 2.0 && item.Width > 1400.0;
                    bool isPureVertDivider = item.Width < 2.0 && item.Height >= 1200.0 && item.Height <= 4500.0;

                    if (isPureHoriz)
                    {
                        // Nếu đường ngang này nằm lơ lửng trên đỉnh dầm hoặc là nắp/đáy của dải khung mặt cắt -> Bỏ qua khi gom cụm!
                        bool nearSecTitle = rawItems.Any(x => x.IsSectionTitle &&
                            x.Box.MinPoint.X >= item.Box.MinPoint.X - 200.0 &&
                            x.Box.MaxPoint.X <= item.Box.MaxPoint.X + 200.0 &&
                            Math.Abs(x.Box.MinPoint.Y - item.Box.MinPoint.Y) < 3500.0);

                        bool nearMainTitle = rawItems.Any(x => x.IsMainBeamTitle &&
                            Math.Abs(x.Box.MinPoint.Y - item.Box.MinPoint.Y) < 600.0);

                        // Đường gióng ngang trang trí phía trên đỉnh dầm (không gắn với bất kỳ nét đứng nào tại 2 đầu)
                        bool isFloatingTopLine = !rawItems.Any(other =>
                            other.Id != item.Id && !(other.Ent is Line && other.Height < 2.0) &&
                            IsBoxesTouching(item.Box, other.Box, 25.0));

                        if (nearSecTitle || nearMainTitle || isFloatingTopLine)
                        {
                            ignoredGridIds.Add(item.Id);
                            continue;
                        }
                    }

                    if (isPureVertDivider)
                    {
                        // Đường kẻ dọc ngăn cách giữa 2 mặt cắt (1-1 | 2-2): không chạm vào cốt thép/dim bên trong
                        bool touchesAnyDimOrText = rawItems.Any(other =>
                            other.Id != item.Id && (other.Ent is Dimension || other.IsTextOrLabel) &&
                            IsBoxesTouching(item.Box, other.Box, 15.0));
                        if (!touchesAnyDimOrText)
                        {
                            ignoredGridIds.Add(item.Id);
                            continue;
                        }
                    }
                }
            }

            // -----------------------------------------------------------------
            // BƯỚC 2: TÁCH RIÊNG NHÃN CHỮ TIÊU ĐỀ ("D1X-1...", "1-1", "2-2"...) ĐỂ GHÉP CHUẨN XÁC Ở CUỐI
            // -----------------------------------------------------------------
            var standaloneLabels = rawItems
                .Where(x => !ignoredGridIds.Contains(x.Id) && (x.IsSectionTitle || x.IsMainBeamTitle))
                .ToList();

            var consumedIds = new HashSet<ObjectId>(ignoredGridIds);
            foreach (var lbl in standaloneLabels)
                consumedIds.Add(lbl.Id);

            // Rào chắn ngang tại toạ độ Y của mọi chữ Tiêu đề dầm chính -> Tuyệt đối cấm gộp Thân dầm với Mặt cắt bên dưới!
            var titleBarriers = standaloneLabels
                .Where(x => x.IsMainBeamTitle)
                .Select(x => (
                    MinX: x.Box.MinPoint.X - 1000.0,
                    MaxX: x.Box.MaxPoint.X + 35000.0,
                    BarrierY: (x.Box.MinPoint.Y + x.Box.MaxPoint.Y) * 0.5))
                .ToList();

            // -----------------------------------------------------------------
            // BƯỚC 3: GOM CỤM HÌNH HỌC (THÂN DẦM DỌC & TỪNG MẶT CẮT NGANG RỜI NHAU)
            // -----------------------------------------------------------------
            var geomGroups = new List<ClusterGroup>();
            foreach (var item in rawItems)
            {
                if (consumedIds.Contains(item.Id)) continue;
                geomGroups.Add(new ClusterGroup
                {
                    Box = item.Box,
                    EntityCount = 1
                });
            }

            // Tự động tính ngưỡng tách cụm theo tỷ lệ thực của bản vẽ (dựa vào Dimscale hoặc chiều cao chữ tiêu đề)
            double detectedUnitScale = 50.0;
            var sampleDims = rawItems.Where(x => x.Ent is Dimension).Select(x => ((Dimension)x.Ent).Dimscale).Where(s => s > 0.5).ToList();
            if (sampleDims.Count > 0)
            {
                detectedUnitScale = sampleDims.GroupBy(s => Math.Round(s)).OrderByDescending(g => g.Count()).First().Key;
            }
            else
            {
                var titleHeights = standaloneLabels.Select(x => x.Height).Where(h => h > 1.0).ToList();
                if (titleHeights.Count > 0) detectedUnitScale = Math.Max(10.0, titleHeights.Average() / 3.5);
            }

            // Quy đổi chuẩn: ở TL 1/50 -> gapX = 180mm (3.6mm giấy), gapY = 140mm (2.8mm giấy)
            double autoGapX = detectedUnitScale * 3.6;
            double autoGapY = detectedUnitScale * 2.8;
            double safeGapX = (mergeGap > 1.0) ? Math.Min(mergeGap, autoGapX * 1.2) : autoGapX;
            double safeGapY = (mergeGap > 1.0) ? Math.Min(mergeGap, autoGapY * 1.2) : autoGapY;

            bool merged = true;
            while (merged)
            {
                merged = false;
                for (int i = 0; i < geomGroups.Count; i++)
                {
                    for (int j = i + 1; j < geomGroups.Count; j++)
                    {
                        if (CanMergeBoxes(geomGroups[i].Box, geomGroups[j].Box, safeGapX, safeGapY, titleBarriers))
                        {
                            Extents3d comb = geomGroups[i].Box;
                            comb.AddExtents(geomGroups[j].Box);
                            geomGroups[i].Box = comb;
                            geomGroups[i].EntityCount += geomGroups[j].EntityCount;
                            geomGroups.RemoveAt(j);
                            j--;
                            merged = true;
                        }
                    }
                }
            }

            // Lọc bỏ rác ngoài lề (như vạch vàng lẻ loi bên trái < 5 đối tượng hoặc quá nhỏ)
            var finalClusters = geomGroups
                .Where(g =>
                {
                    double gw = g.Box.MaxPoint.X - g.Box.MinPoint.X;
                    double gh = g.Box.MaxPoint.Y - g.Box.MinPoint.Y;
                    return g.EntityCount >= 5 && gw >= 300.0 && gh >= 300.0;
                })
                .ToList();

            // -----------------------------------------------------------------
            // BƯỚC 4: HÚT 100% CHỮ TIÊU ĐỀ ("D1X-1", "D1X-2", "1-1", "2-2") VÀO ĐÚNG KHUNG HÌNH VẼ PHÍA TRÊN NÓ!
            // -----------------------------------------------------------------
            foreach (var lbl in standaloneLabels)
            {
                double lx = (lbl.Box.MinPoint.X + lbl.Box.MaxPoint.X) * 0.5;
                double ly = (lbl.Box.MinPoint.Y + lbl.Box.MaxPoint.Y) * 0.5;

                ClusterGroup bestTarget = null;
                double bestScore = double.MaxValue;

                foreach (var grp in finalClusters)
                {
                    double gw = grp.Box.MaxPoint.X - grp.Box.MinPoint.X;
                    double gh = grp.Box.MaxPoint.Y - grp.Box.MinPoint.Y;
                    double aspect = gw / Math.Max(1.0, gh);

                    // LUẬT SẮT 1: Chữ tên dầm chính (D1X-1, D1X-2) CHỈ ĐƯỢC HÚT VÀO THÂN DẦM CHÍNH nằm phía trên nó (không bao giờ hút xuống mặt cắt bên dưới!)
                    if (lbl.IsMainBeamTitle)
                    {
                        bool isBeamBody = aspect >= 2.0 || gw >= 2500.0;
                        if (!isBeamBody) continue;

                        // Tâm chữ tiêu đề phải nằm thấp hơn đỉnh thân dầm, và cách đáy thân dầm không quá 1200mm
                        bool withinBeamX = lx >= (grp.Box.MinPoint.X - 600.0) && lx <= (grp.Box.MaxPoint.X + 600.0);
                        double gapBelowBeam = grp.Box.MinPoint.Y - lbl.Box.MaxPoint.Y; // > 0 nếu chữ nằm ngay dưới chân trục dầm

                        if (withinBeamX && gapBelowBeam >= -gh * 0.6 && gapBelowBeam <= 1200.0)
                        {
                            double score = Math.Abs(gapBelowBeam);
                            if (score < bestScore)
                            {
                                bestScore = score;
                                bestTarget = grp;
                            }
                        }
                    }
                    // LUẬT SẮT 2: Chữ ký hiệu mặt cắt (1-1, 2-2) CHỈ ĐƯỢC HÚT VÀO HÌNH MẶT CẮT NGANG nằm ngay thẳng phía trên nó!
                    else if (lbl.IsSectionTitle)
                    {
                        if (aspect > 2.5) continue; // Không hút chữ 1-1 vào thân dầm dài

                        bool withinSecX = lx >= (grp.Box.MinPoint.X - 250.0) && lx <= (grp.Box.MaxPoint.X + 250.0);
                        double gapBelowSec = grp.Box.MinPoint.Y - lbl.Box.MaxPoint.Y;

                        if (withinSecX && gapBelowSec >= -gh * 0.5 && gapBelowSec <= 1000.0)
                        {
                            double secCx = (grp.Box.MinPoint.X + grp.Box.MaxPoint.X) * 0.5;
                            double score = Math.Abs(gapBelowSec) + Math.Abs(lx - secCx) * 0.5;
                            if (score < bestScore)
                            {
                                bestScore = score;
                                bestTarget = grp;
                            }
                        }
                    }
                }

                if (bestTarget != null)
                {
                    Extents3d expanded = bestTarget.Box;
                    // Mở rộng thêm 35% chiều cao chữ xuống đáy để ôm trọn nét gạch chân %%u của tên dầm & chữ 1-1, 2-2
                    double padY = Math.Max(25.0, lbl.Height * 0.35);
                    Extents3d paddedLblBox = new Extents3d(
                        new Point3d(lbl.Box.MinPoint.X - 15.0, lbl.Box.MinPoint.Y - padY, 0),
                        new Point3d(lbl.Box.MaxPoint.X + 15.0, lbl.Box.MaxPoint.Y + 10.0, 0));
                    expanded.AddExtents(paddedLblBox);
                    bestTarget.Box = expanded;
                }
            }

            // BƯỚC 5 (VÉT SẠCH TEXT PHỤ): Hút nốt các dòng Text nhỏ còn sót (như "TL: 1/50", ghi chú cốt đai/bê tông nằm sát rìa cụm)
            double orphanTextReach = detectedUnitScale * 12.0; // Tương đương 600mm ở TL 1/50
            foreach (var txtItem in rawItems.Where(x => x.IsTextOrLabel && !consumedIds.Contains(x.Id)))
            {
                // Kiểm tra xem Text này đã nằm lọt trong cụm nào chưa
                if (finalClusters.Any(c => IsPointOrBoxInside(txtItem.Box, c.Box, 5.0))) continue;

                double tx = (txtItem.Box.MinPoint.X + txtItem.Box.MaxPoint.X) * 0.5;
                double ty = (txtItem.Box.MinPoint.Y + txtItem.Box.MaxPoint.Y) * 0.5;

                ClusterGroup nearestGrp = null;
                double minDist = double.MaxValue;

                foreach (var grp in finalClusters)
                {
                    double dx = Math.Max(0, Math.Max(grp.Box.MinPoint.X - tx, tx - grp.Box.MaxPoint.X));
                    double dy = Math.Max(0, Math.Max(grp.Box.MinPoint.Y - ty, ty - grp.Box.MaxPoint.Y));
                    double d = Math.Sqrt(dx * dx + dy * dy);

                    if (d <= orphanTextReach && d < minDist)
                    {
                        minDist = d;
                        nearestGrp = grp;
                    }
                }

                if (nearestGrp != null)
                {
                    Extents3d exp = nearestGrp.Box;
                    double padY = Math.Max(20.0, txtItem.Height * 0.35);
                    exp.AddExtents(new Extents3d(
                        new Point3d(txtItem.Box.MinPoint.X - 10.0, txtItem.Box.MinPoint.Y - padY, 0),
                        new Point3d(txtItem.Box.MaxPoint.X + 10.0, txtItem.Box.MaxPoint.Y + 10.0, 0)));
                    nearestGrp.Box = exp;
                }
            }

            return finalClusters
                .Select(c => c.Box)
                .OrderByDescending(b => b.MaxPoint.Y)
                .ThenBy(b => b.MinPoint.X)
                .ToList();
        }

        private static void ScanInsideDatabasePool(
            Transaction tr, ViewBoundInfo info, List<CachedModelEntity> spatialPool, LayoutConfig config, Regex structNameRegex,
            out string mainName, out string secToken, out double? detectedScale, out HashSet<string> cutMarkers)
        {
            mainName = null;
            secToken = null;
            detectedScale = null;
            cutMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Extents3d fBox = info.OriginalExtents;
            double tol = 15.0;

            double? explicitTextScale = null;
            var dimScales = new List<double>();
            var nameCandidates = new List<(string Name, double Score)>();

            bool isBeamTextMode = (config.BeamBlockName ?? "").StartsWith("TEXT:", StringComparison.OrdinalIgnoreCase);
            string prefBeamLayer = isBeamTextMode ? config.BeamBlockName.Substring(5) : "";

            bool isColTextMode = (config.ColumnBlockName ?? "").StartsWith("TEXT:", StringComparison.OrdinalIgnoreCase);
            string prefColLayer = isColTextMode ? config.ColumnBlockName.Substring(5) : "";

            foreach (var item in spatialPool)
            {
                // Kiểm tra đối tượng có giao hoặc nằm trong khung chữ nhật Extents3d không (không cần màn hình Zoom!)
                bool intersects = !(item.Box.MaxPoint.X < fBox.MinPoint.X - tol ||
                                    item.Box.MinPoint.X > fBox.MaxPoint.X + tol ||
                                    item.Box.MaxPoint.Y < fBox.MinPoint.Y - tol ||
                                    item.Box.MinPoint.Y > fBox.MaxPoint.Y + tol);
                if (!intersects) continue;

                // Với Text/Block, yêu cầu tâm của chữ phải nằm lọt trong khung (mở rộng nhẹ 30mm) để không đọc nhầm chữ của khung sát vách
                bool centerInside = item.Center.X >= fBox.MinPoint.X - 30.0 && item.Center.X <= fBox.MaxPoint.X + 30.0 &&
                                    item.Center.Y >= fBox.MinPoint.Y - 30.0 && item.Center.Y <= fBox.MaxPoint.Y + 30.0;

                Entity ent = item.Ent;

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

                if (!centerInside) continue;

                var extractedTexts = new List<(string Text, double Height, Point3d Pos, bool IsPreferredSource)>();

                if (ent is DBText dbTxt)
                {
                    var ts = tr.GetObject(dbTxt.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                    string uni = CleanControlCodes(EncodingConverter.ToUnicode(dbTxt.TextString, ts));
                    bool isPref = (!string.IsNullOrEmpty(prefBeamLayer) && dbTxt.Layer.Equals(prefBeamLayer, StringComparison.OrdinalIgnoreCase))
                               || (!string.IsNullOrEmpty(prefColLayer) && dbTxt.Layer.Equals(prefColLayer, StringComparison.OrdinalIgnoreCase));
                    extractedTexts.Add((uni, dbTxt.Height, item.Center, isPref));
                }
                else if (ent is MText mTxt)
                {
                    var ts = tr.GetObject(mTxt.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                    string uni = CleanControlCodes(EncodingConverter.ToUnicode(mTxt.Contents, ts));
                    bool isPref = (!string.IsNullOrEmpty(prefBeamLayer) && mTxt.Layer.Equals(prefBeamLayer, StringComparison.OrdinalIgnoreCase))
                               || (!string.IsNullOrEmpty(prefColLayer) && mTxt.Layer.Equals(prefColLayer, StringComparison.OrdinalIgnoreCase));
                    extractedTexts.Add((uni, mTxt.TextHeight, item.Center, isPref));
                }
                else if (ent is BlockReference blk)
                {
                    string effName = blk.IsDynamicBlock
                        ? ((BlockTableRecord)tr.GetObject(blk.DynamicBlockTableRecord, OpenMode.ForRead)).Name
                        : blk.Name;

                    bool matchBlkCfg = (!string.IsNullOrEmpty(config.BeamBlockName) && config.BeamBlockName != "*" && effName.Equals(config.BeamBlockName, StringComparison.OrdinalIgnoreCase))
                                    || (!string.IsNullOrEmpty(config.ColumnBlockName) && config.ColumnBlockName != "*" && effName.Equals(config.ColumnBlockName, StringComparison.OrdinalIgnoreCase));

                    // A. Quét các Attribute ĐANG HIỂN THỊ
                    foreach (ObjectId attId in blk.AttributeCollection)
                    {
                        if (!(tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att)) continue;
                        if (!att.Visible || att.Invisible || !IsLayerVisible(tr, blk.Database, att.Layer)) continue;

                        var ts = tr.GetObject(att.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                        string uni = CleanControlCodes(EncodingConverter.ToUnicode(att.TextString, ts));

                        bool matchTag = matchBlkCfg && (
                            config.BeamTagName == "*" || att.Tag.Equals(config.BeamTagName, StringComparison.OrdinalIgnoreCase) ||
                            config.ColumnTagName == "*" || att.Tag.Equals(config.ColumnTagName, StringComparison.OrdinalIgnoreCase));

                        extractedTexts.Add((uni, att.Height, att.Position, matchTag || matchBlkCfg));
                    }

                    // B. Quét cả Text/MText con bên trong trạng thái hiển thị hiện hành (*U...) của Dynamic Block / Static Block
                    if (tr.GetObject(blk.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord btr)
                    {
                        Matrix3d blkMat = blk.BlockTransform;
                        double scaleApprox = Math.Abs(blk.ScaleFactors.Y) > 0.001 ? Math.Abs(blk.ScaleFactors.Y) : 1.0;

                        foreach (ObjectId subId in btr)
                        {
                            if (!(tr.GetObject(subId, OpenMode.ForRead) is Entity subEnt)) continue;
                            if (!subEnt.Visible || subEnt is AttributeDefinition || !IsLayerVisible(tr, blk.Database, subEnt.Layer))
                                continue;

                            if (subEnt is DBText subDt)
                            {
                                var ts = tr.GetObject(subDt.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                                string uni = CleanControlCodes(EncodingConverter.ToUnicode(subDt.TextString, ts));
                                Point3d wPos = subDt.Position.TransformBy(blkMat);
                                extractedTexts.Add((uni, subDt.Height * scaleApprox, wPos, matchBlkCfg));
                            }
                            else if (subEnt is MText subMt)
                            {
                                var ts = tr.GetObject(subMt.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                                string uni = CleanControlCodes(EncodingConverter.ToUnicode(subMt.Contents, ts));
                                Point3d wPos = subMt.Location.TransformBy(blkMat);
                                extractedTexts.Add((uni, subMt.TextHeight * scaleApprox, wPos, matchBlkCfg));
                            }
                        }
                    }
                }

                foreach (var tItem in extractedTexts)
                {
                    if (string.IsNullOrWhiteSpace(tItem.Text)) continue;

                    string[] lines = tItem.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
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
                            double score = tItem.Height * 2.0;
                            if (tItem.IsPreferredSource) score += 1000.0;
                            if (trimmed.IndexOf("SL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                trimmed.IndexOf("L=", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                trimmed.IndexOf("L =", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                trimmed.IndexOf("DẦM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                trimmed.IndexOf("CỘT", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                score += 600.0;
                            }

                            double relY = (tItem.Pos.Y - fBox.MinPoint.Y) / Math.Max(1.0, info.Height);
                            if (relY < 0.40) score += 150.0;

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
                double secCx = (secView.OriginalExtents.MinPoint.X + secView.OriginalExtents.MaxPoint.X) * 0.5;
                double secCy = (secView.OriginalExtents.MinPoint.Y + secView.OriginalExtents.MaxPoint.Y) * 0.5;

                ViewBoundInfo bestParent = null;
                double bestCost = double.MaxValue;

                foreach (var p in parents)
                {
                    Extents3d pExt = p.OriginalExtents;

                    bool isSameRowRight = secCx > pExt.MaxPoint.X - 100.0 &&
                                          secCy <= (pExt.MaxPoint.Y + p.Height * 0.4) &&
                                          secCy >= (pExt.MinPoint.Y - p.Height * 0.4);

                    bool isBelowParent = secCy < pExt.MinPoint.Y + (p.Height * 0.25) &&
                                         secCx >= (pExt.MinPoint.X - 1000.0) &&
                                         secCx <= (pExt.MaxPoint.X + 3500.0);

                    if (!isSameRowRight && !isBelowParent) continue;

                    double dy = isBelowParent ? Math.Max(0, pExt.MinPoint.Y - secView.OriginalExtents.MaxPoint.Y) : 0;
                    double dx = isSameRowRight
                        ? Math.Max(0, secView.OriginalExtents.MinPoint.X - pExt.MaxPoint.X)
                        : Math.Max(0, Math.Max(pExt.MinPoint.X - secCx, secCx - pExt.MaxPoint.X));

                    double cost = isSameRowRight ? (dx * 0.6) : (dy * 1.8 + dx * 0.35);

                    if (!string.IsNullOrEmpty(secToken) &&
                        parentMarkers.TryGetValue(p, out var markers) &&
                        markers.Contains(secToken))
                    {
                        cost *= 0.85;
                    }

                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestParent = p;
                    }
                }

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

        #region Helpers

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
        }

        private class ClusterGroup
        {
            public Extents3d Box;
            public int EntityCount;
        }

        private static bool IsBoxesTouching(Extents3d a, Extents3d b, double tol)
        {
            return !(a.MaxPoint.X + tol < b.MinPoint.X ||
                     b.MaxPoint.X + tol < a.MinPoint.X ||
                     a.MaxPoint.Y + tol < b.MinPoint.Y ||
                     b.MaxPoint.Y + tol < a.MinPoint.Y);
        }

        private static bool IsPointOrBoxInside(Extents3d item, Extents3d frame, double tol)
        {
            double cx = (item.MinPoint.X + item.MaxPoint.X) * 0.5;
            double cy = (item.MinPoint.Y + item.MaxPoint.Y) * 0.5;
            return cx >= frame.MinPoint.X - tol && cx <= frame.MaxPoint.X + tol &&
                   cy >= frame.MinPoint.Y - tol && cy <= frame.MaxPoint.Y + tol;
        }

        private static bool CanMergeBoxes(
            Extents3d a, Extents3d b, double gapX, double gapY,
            List<(double MinX, double MaxX, double BarrierY)> barriers)
        {
            bool close = !(a.MaxPoint.X + gapX < b.MinPoint.X ||
                           b.MaxPoint.X + gapX < a.MinPoint.X ||
                           a.MaxPoint.Y + gapY < b.MinPoint.Y ||
                           b.MaxPoint.Y + gapY < a.MinPoint.Y);
            if (!close) return false;

            double combMinY = Math.Min(a.MinPoint.Y, b.MinPoint.Y);
            double combMaxY = Math.Max(a.MaxPoint.Y, b.MaxPoint.Y);
            double combMinX = Math.Min(a.MinPoint.X, b.MinPoint.X);
            double combMaxX = Math.Max(a.MaxPoint.X, b.MaxPoint.X);

            foreach (var bar in barriers)
            {
                bool overlapX = !(combMaxX < bar.MinX || combMinX > bar.MaxX);
                if (overlapX && combMaxY > bar.BarrierY + 50.0 && combMinY < bar.BarrierY - 50.0)
                    return false;
            }
            return true;
        }

        private static bool IsLayerVisible(Transaction tr, Database db, string layerName)
        {
            if (string.IsNullOrEmpty(layerName)) return true;
            LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (!lt.Has(layerName)) return true;
            LayerTableRecord ltr = (LayerTableRecord)tr.GetObject(lt[layerName], OpenMode.ForRead);
            return !ltr.IsOff && !ltr.IsFrozen;
        }

        private static string ExtractSingleEntityText(Transaction tr, Entity ent)
        {
            if (ent == null || !ent.Visible || !IsLayerVisible(tr, ent.Database, ent.Layer))
                return null;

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
            if (ent is BlockReference blk)
            {
                var parts = new List<string>();

                // 1. Đọc các Attribute ĐANG HIỂN THỊ (bỏ qua các Attribute bị ẩn bởi Visibility State hoặc cờ Invisible)
                if (blk.AttributeCollection.Count > 0)
                {
                    foreach (ObjectId attId in blk.AttributeCollection)
                    {
                        if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att)
                        {
                            if (!att.Visible || att.Invisible || !IsLayerVisible(tr, blk.Database, att.Layer))
                                continue;

                            var ts = tr.GetObject(att.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                            string s = CleanControlCodes(EncodingConverter.ToUnicode(att.TextString, ts));
                            if (!string.IsNullOrWhiteSpace(s)) parts.Add(s);
                        }
                    }
                }

                // 2. Đọc cả các Text/MText tĩnh bên trong Block (dùng blk.BlockTableRecord tức khối *U... hiện hành của Dynamic Block để lọc đúng trạng thái đang bật!)
                if (tr.GetObject(blk.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord btr)
                {
                    foreach (ObjectId subId in btr)
                    {
                        if (!(tr.GetObject(subId, OpenMode.ForRead) is Entity subEnt)) continue;
                        // Trong khối *U của Dynamic Block, đối tượng thuộc trạng thái ẩn sẽ có subEnt.Visible == false
                        if (!subEnt.Visible || !IsLayerVisible(tr, blk.Database, subEnt.Layer)) continue;
                        if (subEnt is AttributeDefinition) continue; // Bỏ qua ATTDEF gốc

                        if (subEnt is DBText subDt)
                        {
                            var ts = tr.GetObject(subDt.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                            string s = CleanControlCodes(EncodingConverter.ToUnicode(subDt.TextString, ts));
                            if (!string.IsNullOrWhiteSpace(s)) parts.Add(s);
                        }
                        else if (subEnt is MText subMt)
                        {
                            var ts = tr.GetObject(subMt.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                            string s = CleanControlCodes(EncodingConverter.ToUnicode(subMt.Contents, ts));
                            if (!string.IsNullOrWhiteSpace(s)) parts.Add(s);
                        }
                    }
                }

                return parts.Count > 0 ? string.Join("\n", parts).Trim() : null;
            }
            return null;
        }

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
            // Bắt đầy đủ D1X-1, D1X-2, D2P-01, DP1, 2D1, KC-01...
            string pattern = $@"(?i)(?:^|[\s(\[{{])(?:DẦM\s+|DAM\s+|CỘT\s+|COT\s+|VÁCH\s+|VACH\s+)?([0-9]*(?:{prefixGroup})[A-Z0-9]*(?:[-_./][A-Z0-9]+)*)(?=$|[\s)\]}},;:])";
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }

        private static bool IsRebarOrElevationNote(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim();

            // Nếu chuỗi có dấu hiệu tiêu đề cấu kiện (SL=, L=, DẦM, CỘT, VÁCH) -> Chắc chắn 100% KHÔNG PHẢI ghi chú cốt thép!
            if (Regex.IsMatch(t, @"(?i)(SL\s*=|L\s*=|DẦM|DAM|CỘT|COT|VÁCH|VACH)")) return false;

            // Cao độ: +3.750, -0.050, ±0.000
            if (Regex.IsMatch(t, @"^[+-±]?\d+[.,]\d{2,3}$")) return true;

            // Cốt thép sử dụng ký hiệu phi rõ ràng (Ø, ø, Φ): ví dụ 2Ø16, Ø8a100, Ø8a100(200)
            if (Regex.IsMatch(t, @"^\d*\s*[ØøΦ]\s*\d{1,2}\b")) return true;

            // Cốt thép viết bằng chữ thường d/D: BẮT BUỘC phải có số lượng đứng trước (2d16, 4D20) HOẶC bước đai phía sau (d8a150, D10@200)
            // và kết thúc chuỗi rõ ràng -> Không bao giờ bắt nhầm tên dầm D1, D2, D1X-2, D1X-4!
            if (Regex.IsMatch(t, @"^(?:\d+\s*[dD]\s*\d{1,2}|[dD]\s*\d{1,2}\s*[aA@/]\s*\d+)(?:\s*\(\d+\))?$")) return true;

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