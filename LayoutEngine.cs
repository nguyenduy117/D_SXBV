using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.AutoCAD.DatabaseServices.Filters;

[assembly: CommandClass(typeof(StructuralLayoutEngine.LayoutEngine))]

namespace StructuralLayoutEngine
{
    public class ViewBoundInfo
    {
        public ObjectId PolyId { get; set; }
        public string ViewName { get; set; } = "VIEW";
        public double SourceScale { get; set; } = 50.0;
        public string Priority { get; set; } = "A";
        public Extents3d OriginalExtents { get; set; }
        public Point3dCollection PolyPoints { get; set; } = new Point3dCollection();
        public double Width => OriginalExtents.MaxPoint.X - OriginalExtents.MinPoint.X;
        public double Height => OriginalExtents.MaxPoint.Y - OriginalExtents.MinPoint.Y;
        public bool IsVerticalMajor => Height > (1.25 * Width);
    }

    public class LayoutEngine
    {
        private static ObjectId _sampleFrameBlockId = ObjectId.Null;
        private static Point3d _sampleRecTopLeft;
        private static double _sampleRecW = 0.0;
        private static double _sampleRecH = 0.0;
        private static Point3d _sampleFrameInsPt;
        private static double _sampleOuterWidth = 0.0;
        private static double _detectedScale = 50.0;
        private static string _frameName = "AMC-khung ten doc";
        private static string _frameInfo = "Tỷ lệ gốc: 1/50";
        private static LayoutConfig _config = LayoutConfig.Load();
        private static int _sxbvUid = 0;
        private static readonly HashSet<ObjectId> _activeBoundIds = new HashSet<ObjectId>();

        private class BeamClusterItem
        {
            public string Name;
            public bool IsSecondary;
            public bool IsSingleSection;
            public ViewBoundInfo Main;
            public List<ViewBoundInfo> Subs;
            public bool Placed;
        }

        private static List<string> GetBlockTags(Database db, string blockName)
        {
            var tags = new List<string>();
            if (string.IsNullOrEmpty(blockName) || blockName == "*" || blockName.StartsWith("TEXT:", StringComparison.OrdinalIgnoreCase))
                return tags;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                if (bt.Has(blockName))
                {
                    BlockTableRecord btr = (BlockTableRecord)tr.GetObject(bt[blockName], OpenMode.ForRead);
                    foreach (ObjectId id in btr)
                    {
                        if (tr.GetObject(id, OpenMode.ForRead) is AttributeDefinition attDef)
                            tags.Add(attDef.Tag);
                    }
                }
                tr.Commit();
            }
            return tags;
        }

        [CommandMethod("KBSET")]
        public void RunKBSet()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;
            Database db = doc.Database;

            bool loop = true;
            while (loop)
            {
                List<string> frameTags = GetBlockTags(db, _config.FrameBlockName);
                List<string> beamTags = GetBlockTags(db, _config.BeamBlockName);
                List<string> colTags = GetBlockTags(db, _config.ColumnBlockName);
                string recStr = (_sampleRecW > 0) ? $"{Math.Round(_sampleRecW)} x {Math.Round(_sampleRecH)}" :
                                (_config.SampleRecW > 0) ? $"{Math.Round(_config.SampleRecW)} x {Math.Round(_config.SampleRecH)}" : "Chưa chọn";

                var win = new KBSetWindow(_frameName, recStr, frameTags, beamTags, colTags, _config);
                Application.ShowModalWindow(win);

                if (win.IsPickBeamRequested)
                {
                    var optEnt = new PromptEntityOptions("\n>> Chọn 1 Block thuộc tính HOẶC Text/MText tiêu đề DẦM mẫu: ");
                    var resEnt = ed.GetEntity(optEnt);
                    if (resEnt.Status == PromptStatus.OK)
                    {
                        using (Transaction tr = db.TransactionManager.StartTransaction())
                        {
                            Entity ent = tr.GetObject(resEnt.ObjectId, OpenMode.ForRead) as Entity;
                            if (ent is BlockReference blk)
                            {
                                string bName = blk.IsDynamicBlock
                                    ? ((BlockTableRecord)tr.GetObject(blk.DynamicBlockTableRecord, OpenMode.ForRead)).Name
                                    : blk.Name;
                                _config.BeamBlockName = bName;
                                var tags = new List<string>();
                                foreach (ObjectId attId in blk.AttributeCollection)
                                {
                                    if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att) tags.Add(att.Tag);
                                }
                                _config.BeamTagName = tags.Count > 0 ? tags[0] : "*";
                                ed.WriteMessage($"\n>> THÀNH CÔNG: Đã nhận diện Block Dầm [{_config.BeamBlockName}]");
                            }
                            else if (ent is DBText txt)
                            {
                                _config.BeamBlockName = $"TEXT:{txt.Layer}";
                                _config.BeamTagName = "*";
                                ed.WriteMessage($"\n>> THÀNH CÔNG: Đã nhận diện Text thường Dầm trên Layer [{txt.Layer}]");
                            }
                            else if (ent is MText mtx)
                            {
                                _config.BeamBlockName = $"TEXT:{mtx.Layer}";
                                _config.BeamTagName = "*";
                                ed.WriteMessage($"\n>> THÀNH CÔNG: Đã nhận diện MText Dầm trên Layer [{mtx.Layer}]");
                            }
                            _config.Save();
                            tr.Commit();
                        }
                    }
                }
                else if (win.IsPickColRequested)
                {
                    var optEnt = new PromptEntityOptions("\n>> Chọn 1 Block thuộc tính HOẶC Text/MText tiêu đề CỘT mẫu: ");
                    var resEnt = ed.GetEntity(optEnt);
                    if (resEnt.Status == PromptStatus.OK)
                    {
                        using (Transaction tr = db.TransactionManager.StartTransaction())
                        {
                            Entity ent = tr.GetObject(resEnt.ObjectId, OpenMode.ForRead) as Entity;
                            if (ent is BlockReference blk)
                            {
                                string bName = blk.IsDynamicBlock
                                    ? ((BlockTableRecord)tr.GetObject(blk.DynamicBlockTableRecord, OpenMode.ForRead)).Name
                                    : blk.Name;
                                _config.ColumnBlockName = bName;
                                var tags = new List<string>();
                                foreach (ObjectId attId in blk.AttributeCollection)
                                {
                                    if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att) tags.Add(att.Tag);
                                }
                                _config.ColumnTagName = tags.Count > 0 ? tags[0] : "*";
                                ed.WriteMessage($"\n>> THÀNH CÔNG: Đã nhận diện Block Cột [{_config.ColumnBlockName}]");
                            }
                            else if (ent is DBText txt)
                            {
                                _config.ColumnBlockName = $"TEXT:{txt.Layer}";
                                _config.ColumnTagName = "*";
                                ed.WriteMessage($"\n>> THÀNH CÔNG: Đã nhận diện Text thường Cột trên Layer [{txt.Layer}]");
                            }
                            else if (ent is MText mtx)
                            {
                                _config.ColumnBlockName = $"TEXT:{mtx.Layer}";
                                _config.ColumnTagName = "*";
                                ed.WriteMessage($"\n>> THÀNH CÔNG: Đã nhận diện MText Cột trên Layer [{mtx.Layer}]");
                            }
                            _config.Save();
                            tr.Commit();
                        }
                    }
                }
                else if (win.IsPickFrameRequested)
                {
                    if (PickFrameAndRec(ed, db)) _config.Save();
                }
                else
                {
                    loop = false;
                }
            }
        }

        /// <summary>
        /// Tự động nhận diện khổ giấy thực tế của Khung tên (A0, A1, A2, A3, A4) để tính đúng Tỷ lệ gốc 1/x
        /// (Khắc phục triệt để lỗi khung A1 bị chia cho 420mm của A3 dẫn đến sai tỷ lệ gấp đôi!)
        /// </summary>
        private static double DetectStandardPaperScale(string blockName, double outerW, double outerH, out string detectedPaper)
        {
            double maxDim = Math.Max(outerW, outerH);
            string upper = (blockName ?? "").ToUpperInvariant();

            double basePaperLongSide = 420.0; // Mặc định A3
            detectedPaper = "A3";

            if (Regex.IsMatch(upper, @"(^|[_\-\s])A0($|[_\-\s])")) { basePaperLongSide = 1189.0; detectedPaper = "A0"; }
            else if (Regex.IsMatch(upper, @"(^|[_\-\s])A1($|[_\-\s])")) { basePaperLongSide = 841.0; detectedPaper = "A1"; }
            else if (Regex.IsMatch(upper, @"(^|[_\-\s])A2($|[_\-\s])")) { basePaperLongSide = 594.0; detectedPaper = "A2"; }
            else if (Regex.IsMatch(upper, @"(^|[_\-\s])A3($|[_\-\s])")) { basePaperLongSide = 420.0; detectedPaper = "A3"; }
            else if (Regex.IsMatch(upper, @"(^|[_\-\s])A4($|[_\-\s])")) { basePaperLongSide = 297.0; detectedPaper = "A4"; }
            else
            {
                // Nếu tên Block không ghi A1/A2/A3 -> khớp với tích số (Khổ giấy chuẩn x Tỷ lệ chuẩn) gần nhất
                var paperSizes = new[] { ("A3", 420.0), ("A1", 841.0), ("A2", 594.0), ("A0", 1189.0), ("A4", 297.0) };
                var commonScales = new[] { 1.0, 10.0, 20.0, 25.0, 30.0, 40.0, 50.0, 75.0, 100.0, 150.0, 200.0 };

                double bestErr = double.MaxValue;
                double bestScale = 50.0;
                foreach (var (pName, pLen) in paperSizes)
                {
                    foreach (double sc in commonScales)
                    {
                        double err = Math.Abs(maxDim - (pLen * sc)) / (pLen * sc);
                        if (err < bestErr)
                        {
                            bestErr = err;
                            bestScale = sc;
                            detectedPaper = pName;
                            basePaperLongSide = pLen;
                        }
                    }
                }
                if (bestErr < 0.04) return bestScale;
            }

            double rawScale = maxDim / basePaperLongSide;
            if (rawScale < 2.0) return Math.Round(rawScale, 2);
            double snapped = Math.Round(rawScale / 5.0) * 5.0;
            return snapped > 0 ? snapped : 50.0;
        }

        private static bool PickFrameAndRec(Editor ed, Database db)
        {
            var optBlk = new PromptEntityOptions("\n>> Bước 1: Chọn Block Khung tên mẫu: ");
            optBlk.SetRejectMessage("\nChỉ chọn Block Khung tên!");
            optBlk.AddAllowedClass(typeof(BlockReference), exactMatch: true);
            var resBlk = ed.GetEntity(optBlk);
            if (resBlk.Status != PromptStatus.OK) return false;

            var optPl = new PromptEntityOptions("\n>> Bước 2: Chọn hình chữ nhật Polyline (Rec) khung làm việc bên trong: ");
            optPl.SetRejectMessage("\nChỉ chọn Polyline khung làm việc!");
            optPl.AddAllowedClass(typeof(Polyline), exactMatch: true);
            var resPl = ed.GetEntity(optPl);
            if (resPl.Status != PromptStatus.OK) return false;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                BlockReference blk = tr.GetObject(resBlk.ObjectId, OpenMode.ForRead) as BlockReference;
                Polyline pl = tr.GetObject(resPl.ObjectId, OpenMode.ForRead) as Polyline;

                _sampleFrameBlockId = blk.ObjectId;
                _sampleFrameInsPt = blk.Position;
                _frameName = blk.IsDynamicBlock
                    ? ((BlockTableRecord)tr.GetObject(blk.DynamicBlockTableRecord, OpenMode.ForRead)).Name
                    : blk.Name;

                Extents3d rExt = pl.GeometricExtents;
                _sampleRecW = rExt.MaxPoint.X - rExt.MinPoint.X;
                _sampleRecH = rExt.MaxPoint.Y - rExt.MinPoint.Y;
                _sampleRecTopLeft = new Point3d(rExt.MinPoint.X, rExt.MaxPoint.Y, 0.0);

                _config.FrameBlockName = _frameName;
                _config.SampleRecW = _sampleRecW;
                _config.SampleRecH = _sampleRecH;
                _config.DeltaInsX = _sampleFrameInsPt.X - _sampleRecTopLeft.X;
                _config.DeltaInsY = _sampleFrameInsPt.Y - _sampleRecTopLeft.Y;

                Extents3d fExt = blk.GeometricExtents;
                _sampleOuterWidth = fExt.MaxPoint.X - fExt.MinPoint.X;
                double outerH = fExt.MaxPoint.Y - fExt.MinPoint.Y;
                _config.SampleOuterW = _sampleOuterWidth;

                _detectedScale = DetectStandardPaperScale(_frameName, _sampleOuterWidth, outerH, out string paperType);
                _config.DetectedScale = _detectedScale;
                _frameInfo = $"Khổ {paperType} - Tỷ lệ gốc: 1/{_detectedScale}";

                foreach (ObjectId attId in blk.AttributeCollection)
                {
                    if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att)
                    {
                        string tagUpper = att.Tag.ToUpper();
                        if (tagUpper.Contains("DONG1") || tagUpper == "TIEUDE_1") _config.TagLine1 = att.Tag;
                        if (tagUpper.Contains("DONG2") || tagUpper == "TIEUDE_2") _config.TagLine2 = att.Tag;
                        if (tagUpper.Contains("KHBV") || tagUpper.Contains("SO_BV") || tagUpper.Contains("SHEET")) _config.TagSheetNo = att.Tag;
                    }
                }

                _config.Save();
                tr.Commit();
            }
            ed.WriteMessage($"\n>> THÀNH CÔNG: Đã nhận diện [{_frameName}] - {_frameInfo} (Vùng Rec gốc: {Math.Round(_sampleRecW)}x{Math.Round(_sampleRecH)} mm)");
            return true;
        }

        [CommandMethod("SXBV")]
        [CommandMethod("SX")]
        public void RunLayoutTool()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;

            bool keepRunning = true;
            while (keepRunning)
            {
                var win = new LayoutWindow(_frameName, _frameInfo, _config);
                Application.ShowModalWindow(win);
                _config = win.Config;

                if (win.IsPickRequested)
                {
                    PickFrameAndRec(ed, doc.Database);
                }
                else if (win.IsRunRequested)
                {
                    keepRunning = false;
                    ExecuteLayoutProcess(doc, _config);
                }
                else
                {
                    keepRunning = false;
                }
            }
        }

        private static void ExecuteLayoutProcess(Document doc, LayoutConfig config)
        {
            Database db = doc.Database;
            Editor ed = doc.Editor;

            if (_sampleFrameBlockId == ObjectId.Null || _sampleRecW <= 0)
            {
                if (!PickFrameAndRec(ed, db)) return;
            }

            // Kiểm tra lại ObjectId của khung mẫu phòng trường hợp chuyển bản vẽ khác
            using (Transaction trCheck = db.TransactionManager.StartTransaction())
            {
                if (_sampleFrameBlockId.Database != db || _sampleFrameBlockId.IsErased)
                {
                    trCheck.Commit();
                    if (!PickFrameAndRec(ed, db)) return;
                }
                else
                {
                    // Tự động cập nhật lại tỷ lệ gốc chuẩn khổ giấy A1/A2/A3 nếu trước đó bị lưu nhầm 1/200
                    BlockReference blkSample = trCheck.GetObject(_sampleFrameBlockId, OpenMode.ForRead) as BlockReference;
                    if (blkSample != null)
                    {
                        Extents3d fExt = blkSample.GeometricExtents;
                        _detectedScale = DetectStandardPaperScale(_frameName, fExt.MaxPoint.X - fExt.MinPoint.X, fExt.MaxPoint.Y - fExt.MinPoint.Y, out string pType);
                        _frameInfo = $"Khổ {pType} - Tỷ lệ gốc: 1/{_detectedScale}";
                    }
                    trCheck.Commit();
                }
            }

            short oldOsm = (short)Application.GetSystemVariable("OSMODE");
            try
            {
                Application.SetSystemVariable("OSMODE", 0);
                Application.SetSystemVariable("CMDECHO", 0);
                Application.SetSystemVariable("XCLIPFRAME", 0);
            }
            catch { }

            var pso = new PromptSelectionOptions
            {
                MessageForAdding = "\n>> Quét chọn các Khung bao (Khungbao_NoPrint, khung tool khác hoặc khung Polyline kín): "
            };
            TypedValue[] filterList = new TypedValue[]
            {
                new TypedValue((int)DxfCode.Start, "LWPOLYLINE")
            };
            var selRes = ed.GetSelection(pso, new SelectionFilter(filterList));
            if (selRes.Status != PromptStatus.OK)
            {
                try { Application.SetSystemVariable("OSMODE", oldOsm); } catch { }
                return;
            }

            var ptRes = ed.GetPoint("\n>> Pick chọn GÓC TRÊN - TRÁI KHUNG REC cho bản vẽ đầu tiên: ");
            if (ptRes.Status != PromptStatus.OK)
            {
                try { Application.SetSystemVariable("OSMODE", oldOsm); } catch { }
                return;
            }
            Point3d ptPlace = ptRes.Value;

            using (DntProgressWindow prog = DntProgressWindow.ShowOverlay("⚡ ĐANG PHÂN TÍCH & SẮP XẾP BẢN VẼ"))
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                prog.Report(2.5, "Đang quét & lọc danh sách khung bao đối tượng...");
                EnsureLayer(db, tr, "SXBV_PhanCach", 8, "HIDDEN", LineWeight.LineWeight018);

                var allPolys = new List<Polyline>();
                foreach (SelectedObject selObj in selRes.Value)
                {
                    if (selObj == null) continue;
                    if (tr.GetObject(selObj.ObjectId, OpenMode.ForRead) is Polyline pl) allPolys.Add(pl);
                }

                var targetPolyIds = allPolys
                    .Where(p => p.Layer.Equals("Khungbao_NoPrint", StringComparison.OrdinalIgnoreCase)
                             || p.GetXDataForApplication("LAYOUT_TOOL_DATA") != null)
                    .Select(p => p.ObjectId)
                    .ToList();

                if (targetPolyIds.Count == 0)
                {
                    var candidateBoxes = allPolys
                        .Where(p => p.XData != null || (p.Closed && p.NumberOfVertices >= 4 && IsValidOuterFrameCandidate(p)))
                        .ToList();

                    targetPolyIds = candidateBoxes
                        .Where(p => !candidateBoxes.Any(other => other.ObjectId != p.ObjectId && IsStrictlyInside(p.GeometricExtents, other.GeometricExtents)))
                        .Select(p => p.ObjectId)
                        .ToList();
                }

                _activeBoundIds.Clear();
                foreach (var id in targetPolyIds) _activeBoundIds.Add(id);

                prog.Report(12.0, $"Đang nhận diện thông minh {targetPolyIds.Count} khung chi tiết...");
                List<ViewBoundInfo> rawViews = UniversalViewReader.ReadViewsFromPolylines(ed, db, tr, targetPolyIds, config);
                if (rawViews.Count == 0)
                {
                    try { Application.SetSystemVariable("OSMODE", oldOsm); } catch { }
                    return;
                }

                prog.Report(22.0, $"Đang nạp dữ liệu hình học cho {rawViews.Count} khung chi tiết...");
                Extents3d sourceRegion = rawViews[0].OriginalExtents;
                for (int i = 1; i < rawViews.Count; i++) sourceRegion.AddExtents(rawViews[i].OriginalExtents);
                List<Entity> dbSourceEntities = CollectSourceEntitiesInRegion(db, tr, sourceRegion);
                prog.Report(25.0, "Hoàn tất phân tích cấu trúc! Bắt đầu dàn trang...");

                var colPrefixes = config.ColumnPrefixes.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var beamPrefixes = config.BeamPrefixes.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);

                bool hasExplicitBeamName = rawViews.Any(v => beamPrefixes.Any(p => v.ViewName.StartsWith(p, StringComparison.OrdinalIgnoreCase)));
                bool isColumnSession = !hasExplicitBeamName &&
                    (rawViews.Any(v => colPrefixes.Any(p => v.ViewName.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                     || rawViews.Count(v => v.IsVerticalMajor && v.Priority == "A") > rawViews.Count(v => !v.IsVerticalMajor && v.Priority == "A"));

                double frameScaleFactor = config.TargetScale / _detectedScale;
                double scaledRecW = _sampleRecW * frameScaleFactor;
                double scaledRecH = _sampleRecH * frameScaleFactor;
                double scaledOuterW = _sampleOuterWidth * frameScaleFactor;
                double frameStepX = scaledOuterW + config.DFrame;
                double availW = scaledRecW - (2.0 * config.Dx);
                double availH = scaledRecH - (2.0 * config.Dy);

                int curFrameIdx = 0;
                List<string> currentFrameItems = new List<string>();
                var currentSheetPlacedIds = new List<ObjectId>();
                ObjectId currentFrameBlkId = SpawnFrameNative(ed, curFrameIdx, ptPlace, frameStepX, frameScaleFactor);

                BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                BlockTableRecord modelSpace = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                // ==================================================================
                // LUỒNG 1: XỬ LÝ CỘT (CẮT ĐỨNG THEO Y & DỒN CỘT SANG PHẢI)
                // ==================================================================
                if (isColumnSession)
                {
                    Point3d curRecTop = new Point3d(ptPlace.X + (curFrameIdx * frameStepX), ptPlace.Y, 0);
                    double curX = curRecTop.X + config.Dx;
                    double rowTopY = curRecTop.Y - config.Dy;
                    bool isFirstInFrame = true;
                    double sheetUsedMaxX = curX;
                    double sheetUsedMinY = rowTopY;

                    var colClusters = rawViews
                        .GroupBy(v => v.ViewName, StringComparer.OrdinalIgnoreCase)
                        .Select(g => new
                        {
                            Name = g.Key,
                            Main = g.FirstOrDefault(v => v.Priority.Equals("A", StringComparison.OrdinalIgnoreCase)) ?? g.First(),
                            Subs = g.Where(v => v.Priority.Equals("B", StringComparison.OrdinalIgnoreCase))
                                    .OrderByDescending(v => v.OriginalExtents.MaxPoint.Y)
                                    .ToList()
                        })
                        .OrderBy(c => NaturalSortKey(c.Name))
                        .ToList();

                    int colDone = 0;
                    int colTotal = Math.Max(1, colClusters.Count);
                    foreach (var cluster in colClusters)
                    {
                        colDone++;
                        double pctCol = 25.0 + (71.0 * colDone / colTotal);
                        prog.Report(pctCol, $"Đang sắp xếp cụm cột {cluster.Name} ({colDone}/{colTotal})...");
                        double colScale = config.TargetScale / cluster.Main.SourceScale;
                        double mainColW = cluster.Main.Width * colScale;
                        double mainColH = cluster.Main.Height * colScale;

                        double effStepH = Math.Max(500.0, availH - config.Overlap);
                        int numSegments = (mainColH > availH) ? (1 + (int)Math.Ceiling((mainColH - availH) / effStepH)) : 1;
                        double totalRequiredClusterW = (numSegments * (mainColW + config.Dx)) +
                            cluster.Subs.Sum(s => s.Width * (config.TargetScale / s.SourceScale) + config.Dx) - config.Dx;

                        curRecTop = new Point3d(ptPlace.X + (curFrameIdx * frameStepX), ptPlace.Y, 0);
                        double frameLimitX = curRecTop.X + scaledRecW - config.Dx;

                        if (!isFirstInFrame && (curX + totalRequiredClusterW > frameLimitX + 1.0))
                        {
                            ApplySheetCentering(tr, currentSheetPlacedIds, curRecTop, scaledRecW, scaledRecH, config, sheetUsedMaxX, sheetUsedMinY);
                            currentSheetPlacedIds.Clear();

                            FinalizeTitleBlock(tr, currentFrameBlkId, currentFrameItems, curFrameIdx, config);
                            currentFrameItems.Clear();

                            curFrameIdx++;
                            currentFrameBlkId = SpawnFrameNative(ed, curFrameIdx, ptPlace, frameStepX, frameScaleFactor);
                            curRecTop = new Point3d(ptPlace.X + (curFrameIdx * frameStepX), ptPlace.Y, 0);

                            curX = curRecTop.X + config.Dx;
                            rowTopY = curRecTop.Y - config.Dy;
                            sheetUsedMaxX = curX;
                            sheetUsedMinY = rowTopY;
                            isFirstInFrame = true;
                        }

                        if (!isFirstInFrame)
                        {
                            ObjectId sepId = DrawVerticalSeparatorLine(modelSpace, curX - (config.Dx / 2.0), curRecTop.Y, curRecTop.Y - scaledRecH, config.TargetScale);
                            if (!config.CenterY) currentSheetPlacedIds.Add(sepId);
                        }

                        currentFrameItems.Add(cluster.Name);

                        _sxbvUid++;
                        string mainBlkName = $"VIEW_{SanitizeBlockName(cluster.Main.ViewName)}_{DateTime.Now.Millisecond}_{_sxbvUid}";
                        Point3d mTopLeft = new Point3d(cluster.Main.OriginalExtents.MinPoint.X, cluster.Main.OriginalExtents.MaxPoint.Y, 0.0);
                        ObjectId blockDefId = CreateBlockFromDatabase(db, tr, mainBlkName, mTopLeft, cluster.Main, dbSourceEntities);

                        if (mainColH > availH)
                        {
                            double remainH = mainColH;
                            double segOffsetH = 0.0;
                            int colSegIdx = 0;

                            while (remainH > 1.0)
                            {
                                double segClipH = (remainH > availH) ? availH : remainH;
                                Point3d targetPt = new Point3d(curX, rowTopY + (mainColH - segClipH - segOffsetH), 0.0);

                                BlockReference blkRef = new BlockReference(targetPt, blockDefId) { ScaleFactors = new Scale3d(colScale) };
                                modelSpace.AppendEntity(blkRef);
                                tr.AddNewlyCreatedDBObject(blkRef, true);
                                currentSheetPlacedIds.Add(blkRef.ObjectId);

                                double hideMargin = 4.0;
                                double clipLeft = curX + hideMargin;
                                double clipRight = curX + mainColW - hideMargin;
                                double clipTop = (remainH > availH) ? rowTopY : (rowTopY - hideMargin);
                                double clipBottom = (colSegIdx == 0) ? (rowTopY - segClipH + hideMargin) : (rowTopY - segClipH);

                                ApplyNativeXClip(tr, blkRef,
                                    new Point3d(clipLeft, clipBottom, 0.0),
                                    new Point3d(clipRight, clipTop, 0.0));

                                if (colSegIdx > 0)
                                    currentSheetPlacedIds.Add(DrawHorizontalZigzag(modelSpace, curX, curX + mainColW, rowTopY - segClipH, config.TargetScale));
                                if (remainH > availH)
                                    currentSheetPlacedIds.Add(DrawHorizontalZigzag(modelSpace, curX, curX + mainColW, rowTopY, config.TargetScale));

                                sheetUsedMaxX = Math.Max(sheetUsedMaxX, curX + mainColW);
                                sheetUsedMinY = Math.Min(sheetUsedMinY, rowTopY - segClipH);
                                curX += mainColW + config.Dx;

                                if (remainH > availH)
                                {
                                    remainH -= effStepH;
                                    segOffsetH += effStepH;
                                }
                                else remainH = 0.0;

                                colSegIdx++;
                            }
                        }
                        else
                        {
                            Point3d targetPt = new Point3d(curX, rowTopY, 0.0);
                            BlockReference blkRef = new BlockReference(targetPt, blockDefId) { ScaleFactors = new Scale3d(colScale) };
                            modelSpace.AppendEntity(blkRef);
                            tr.AddNewlyCreatedDBObject(blkRef, true);
                            currentSheetPlacedIds.Add(blkRef.ObjectId);

                            sheetUsedMaxX = Math.Max(sheetUsedMaxX, curX + mainColW);
                            sheetUsedMinY = Math.Min(sheetUsedMinY, rowTopY - mainColH);
                            curX += mainColW + config.Dx;
                        }

                        foreach (var sub in cluster.Subs)
                        {
                            double sScale = config.TargetScale / sub.SourceScale;
                            double sW = sub.Width * sScale;
                            double sH = sub.Height * sScale;

                            _sxbvUid++;
                            string subBlkName = $"VIEW_{SanitizeBlockName(sub.ViewName)}_{DateTime.Now.Millisecond}_{_sxbvUid}";
                            Point3d sTopLeft = new Point3d(sub.OriginalExtents.MinPoint.X, sub.OriginalExtents.MaxPoint.Y, 0.0);
                            ObjectId sBlockDefId = CreateBlockFromDatabase(db, tr, subBlkName, sTopLeft, sub, dbSourceEntities);

                            Point3d sTargetPt = new Point3d(curX, rowTopY, 0.0);
                            BlockReference sBlkRef = new BlockReference(sTargetPt, sBlockDefId) { ScaleFactors = new Scale3d(sScale) };
                            modelSpace.AppendEntity(sBlkRef);
                            tr.AddNewlyCreatedDBObject(sBlkRef, true);
                            currentSheetPlacedIds.Add(sBlkRef.ObjectId);

                            sheetUsedMaxX = Math.Max(sheetUsedMaxX, curX + sW);
                            sheetUsedMinY = Math.Min(sheetUsedMinY, rowTopY - sH);
                            curX += sW + config.Dx;
                        }

                        isFirstInFrame = false;
                    }

                    ApplySheetCentering(tr, currentSheetPlacedIds, curRecTop, scaledRecW, scaledRecH, config, sheetUsedMaxX, sheetUsedMinY);
                }
                // ==================================================================
                // LUỒNG 2: XỬ LÝ DẦM THÔNG MINH (BÁM SÁT CẤU HÌNH UI & TỐI ƯU KHÔNG GIAN)
                // ==================================================================
                else
                {
                    Func<string, bool> isSecondaryBeam = name =>
                    {
                        if (string.IsNullOrWhiteSpace(name)) return false;
                        string upper = name.Trim().ToUpper();
                        return Regex.IsMatch(upper, @"^[0-9]*D[A-Z0-9]*P[0-9]*([-_/].*)?$") || upper.StartsWith("DP");
                    };

                    var allClusters = rawViews
                        .GroupBy(v => v.ViewName, StringComparer.OrdinalIgnoreCase)
                        .Select(g =>
                        {
                            var mainView = g.FirstOrDefault(v => v.Priority.Equals("A", StringComparison.OrdinalIgnoreCase)) ?? g.First();
                            var subViews = g.Where(v => v.ObjectIdSafe() != mainView.ObjectIdSafe() && v.Priority.Equals("B", StringComparison.OrdinalIgnoreCase))
                                            .OrderBy(v => v.OriginalExtents.MinPoint.X).ToList();
                            bool isSingleSection = subViews.Count == 0 && (mainView.Width / Math.Max(1.0, mainView.Height) < 2.2);

                            return new BeamClusterItem
                            {
                                Name = g.Key,
                                IsSecondary = isSecondaryBeam(g.Key),
                                IsSingleSection = isSingleSection,
                                Main = mainView,
                                Subs = subViews,
                                Placed = false
                            };
                        })
                        .OrderBy(c => c.IsSingleSection ? 2 : (c.IsSecondary ? 1 : 0))
                        .ThenBy(c => NaturalSortKey(c.Name))
                        .ToList();

                    var standardBeams = allClusters.Where(c => !c.IsSingleSection).ToList();
                    var singleSections = allClusters.Where(c => c.IsSingleSection).ToList();

                    Point3d originRecTop = new Point3d(ptPlace.X + (curFrameIdx * frameStepX), ptPlace.Y, 0.0);
                    double recExactLeftX = originRecTop.X;
                    double recExactRightX = originRecTop.X + scaledRecW;
                    double recExactTopY = originRecTop.Y;
                    double recExactBotY = originRecTop.Y - scaledRecH;

                    double frameLeftX = recExactLeftX + config.Dx;
                    double frameRightX = recExactRightX - config.Dx;
                    // Biên kiểm tra đáy đàn hồi nhẹ (0.35 * Dy) để không đẩy oan tầng cuối sang tờ thứ 7 dư thừa!
                    double frameBottomY = recExactBotY + (config.Dy * 0.35);

                    double rowTopY_Local = recExactTopY - config.Dy;
                    double currentRowCeilingY = recExactTopY; // Biên đỉnh thực tế của tầng hiện tại (Tầng 1 chạm thẳng mép trên Khung Rec!)
                    double rowMaxHeight = 0.0;
                    double currentX = frameLeftX;
                    bool isFirstInFrame = true;
                    double sheetUsedMaxX = frameLeftX;
                    double sheetUsedMinY = rowTopY_Local;

                    // Danh sách các toạ độ X cần kẻ vách ngăn đứng suốt chiều cao tầng hiện tại (chờ chốt biên đáy tầng để nối khít 100%)
                    var pendingRowVertXs = new List<double>();

                    // Khoảng cách phân tầng gọn gàng theo đúng Dy người dùng thiết lập
                    double rowSeparatorGap = Math.Max(config.Dy * 1.15, 220.0);

                    // Hàm chốt toàn bộ vách ngăn đứng của tầng hiện tại nối thẳng từ Biên đỉnh tầng xuống Biên đáy tầng (yFloorBound)
                    Action<double> flushPendingRowVerticals = (double yFloorBound) =>
                    {
                        foreach (double vx in pendingRowVertXs)
                        {
                            currentSheetPlacedIds.Add(DrawVerticalSeparatorLine(modelSpace, vx, currentRowCeilingY, yFloorBound, config.TargetScale));
                        }
                        pendingRowVertXs.Clear();
                    };

                    // Hàm chuyển sang tờ khung tên mới (tự động kéo toàn bộ vách ngăn đứng tầng cuối chạm thẳng đáy Khung Rec!)
                    Action advanceToNewFrame = () =>
                    {
                        // Kéo toàn bộ vách ngăn đứng của tầng dưới cùng chạm khít mép dưới Khung Rec!
                        flushPendingRowVerticals(recExactBotY);

                        ApplySheetCentering(tr, currentSheetPlacedIds, originRecTop, scaledRecW, scaledRecH, config, sheetUsedMaxX, sheetUsedMinY);
                        currentSheetPlacedIds.Clear();

                        FinalizeTitleBlock(tr, currentFrameBlkId, currentFrameItems, curFrameIdx, config);
                        currentFrameItems.Clear();

                        curFrameIdx++;
                        currentFrameBlkId = SpawnFrameNative(ed, curFrameIdx, ptPlace, frameStepX, frameScaleFactor);

                        originRecTop = new Point3d(ptPlace.X + (curFrameIdx * frameStepX), ptPlace.Y, 0.0);
                        recExactLeftX = originRecTop.X;
                        recExactRightX = originRecTop.X + scaledRecW;
                        recExactTopY = originRecTop.Y;
                        recExactBotY = originRecTop.Y - scaledRecH;

                        frameLeftX = recExactLeftX + config.Dx;
                        frameRightX = recExactRightX - config.Dx;
                        frameBottomY = recExactBotY + (config.Dy * 0.35);

                        rowTopY_Local = recExactTopY - config.Dy;
                        currentRowCeilingY = recExactTopY;
                        currentX = frameLeftX;
                        rowMaxHeight = 0.0;
                        sheetUsedMaxX = frameLeftX;
                        sheetUsedMinY = rowTopY_Local;
                        isFirstInFrame = true;
                    };

                    // Đánh giá bố cục cụm dầm (xếp mặt cắt bên phải 1 hàng / ma trận 2D hoặc xếp dưới bụng dầm)
                    void EvaluateBeamLayout(BeamClusterItem cl, double availRowWidth,
                        out int sideSubCols, out double reqW, out double estTotalH)
                    {
                        sideSubCols = 0;
                        double mScale = config.TargetScale / cl.Main.SourceScale;
                        double mW = cl.Main.Width * mScale;
                        double mH = cl.Main.Height * mScale;

                        if (cl.Subs.Count == 0 && mW <= availRowWidth + 1.0 && mW <= availW + 1.0)
                        {
                            sideSubCols = 1;
                            reqW = mW;
                            estTotalH = mH;
                            return;
                        }

                        double maxSubW = cl.Subs.Count > 0 ? cl.Subs.Max(s => s.Width * (config.TargetScale / s.SourceScale)) : 0.0;
                        double maxSubH = cl.Subs.Count > 0 ? cl.Subs.Max(s => s.Height * (config.TargetScale / s.SourceScale)) : 0.0;

                        if (mW <= availW + 1.0 && cl.Subs.Count > 0)
                        {
                            double remainRight = availRowWidth - mW - config.Dx;
                            if (remainRight >= maxSubW)
                            {
                                var sortedWidths = cl.Subs.Select(s => s.Width * (config.TargetScale / s.SourceScale)).ToList();
                                for (int c = cl.Subs.Count; c >= 1; c--)
                                {
                                    int rowsNeeded = (int)Math.Ceiling((double)cl.Subs.Count / c);
                                    double matW = 0;
                                    for (int r = 0; r < rowsNeeded; r++)
                                    {
                                        double rW = 0;
                                        for (int col = 0; col < c; col++)
                                        {
                                            int sIdx = r * c + col;
                                            if (sIdx >= sortedWidths.Count) break;
                                            rW += sortedWidths[sIdx] + (col > 0 ? config.Dx : 0);
                                        }
                                        if (rW > matW) matW = rW;
                                    }

                                    double matH = rowsNeeded * maxSubH + (rowsNeeded - 1) * config.Dy;
                                    if (matW <= remainRight + 1.0 && (rowsNeeded == 1 || (config.IsOptimized && matH <= mH * 1.35)))
                                    {
                                        sideSubCols = c;
                                        reqW = mW + config.Dx + matW;
                                        estTotalH = Math.Max(mH, matH);
                                        return;
                                    }
                                }
                            }
                        }

                        double subRow1W = cl.Subs.Sum(s => s.Width * (config.TargetScale / s.SourceScale) + config.Dx) - (cl.Subs.Count > 0 ? config.Dx : 0);
                        reqW = Math.Min(availW, Math.Max(mW, subRow1W));

                        double effStepW = Math.Max(1000.0, availW - config.Overlap);
                        int beamSegs = (mW > availW) ? (1 + (int)Math.Ceiling((mW - availW) / effStepW)) : 1;
                        double bodyTotalH = (beamSegs * mH) + ((beamSegs - 1) * config.Dy);

                        int subRows = 0;
                        if (cl.Subs.Count > 0)
                        {
                            subRows = 1;
                            double runW = 0;
                            foreach (var sub in cl.Subs)
                            {
                                double sW = sub.Width * (config.TargetScale / sub.SourceScale);
                                if (runW > 0 && runW + sW > availW + 1.0)
                                {
                                    subRows++;
                                    runW = sW + config.Dx;
                                }
                                else runW += sW + config.Dx;
                            }
                        }
                        double subsTotalH = subRows > 0 ? (subRows * maxSubH + (subRows - 1) * config.Dy + config.Dy) : 0.0;
                        estTotalH = bodyTotalH + subsTotalH;
                    }

                    // -------------------------------------------------------------
                    // PHẦN A: DÀN TRANG DẦM CHÍNH + TỰ RÚT MẶT CẮT ĐƠN LẤP GÓC CHẾT KHÉP KÍN NÉT ĐỨT
                    // -------------------------------------------------------------
                    int idxMain = 0;
                    while (idxMain < standardBeams.Count)
                    {
                        if (standardBeams[idxMain].Placed) { idxMain++; continue; }

                        BeamClusterItem chosen = standardBeams[idxMain];
                        double remainRowW = (frameRightX - currentX);

                        EvaluateBeamLayout(chosen, isFirstInFrame ? availW : remainRowW,
                            out int sideCols, out double reqW, out double estH);

                        bool needNewRow = false;
                        if (!isFirstInFrame && (currentX + reqW > frameRightX + 1.0 || sideCols == 0))
                        {
                            BeamClusterItem gapFiller = null;
                            if (config.IsOptimized && remainRowW >= 1400.0 && rowMaxHeight > 0)
                            {
                                int lookLimit = Math.Min(standardBeams.Count, idxMain + 10);
                                for (int k = idxMain + 1; k < lookLimit; k++)
                                {
                                    if (standardBeams[k].Placed) continue;
                                    EvaluateBeamLayout(standardBeams[k], remainRowW, out int kCols, out double kW, out double kH);
                                    if (kCols > 0 && (currentX + kW <= frameRightX + 1.0) && (rowTopY_Local - kH >= frameBottomY))
                                    {
                                        gapFiller = standardBeams[k];
                                        sideCols = kCols;
                                        reqW = kW;
                                        estH = kH;
                                        break;
                                    }
                                }
                            }

                            if (gapFiller != null) chosen = gapFiller;
                            else needNewRow = true;
                        }

                        if (needNewRow)
                        {
                            // Trước khi xuống tầng mới: thử rút Mặt cắt đơn lấp đầy phần trống bên phải tầng hiện tại
                            if (config.IsOptimized && remainRowW >= 1300.0 && rowMaxHeight >= 900.0)
                            {
                                var pendingSingles = singleSections.Where(s => !s.Placed).ToList();
                                foreach (var sg in pendingSingles)
                                {
                                    double sgScale = config.TargetScale / sg.Main.SourceScale;
                                    double sgW = sg.Main.Width * sgScale;
                                    double sgH = sg.Main.Height * sgScale;

                                    if (currentX + sgW <= frameRightX + 1.0 && sgH <= rowMaxHeight + 200.0)
                                    {
                                        // Ghi nhận toạ độ X vách ngăn đứng để lát nữa chốt chạm khít từ trần tầng xuống sàn tầng!
                                        pendingRowVertXs.Add(currentX - (config.Dx * 0.5));

                                        sg.Placed = true;
                                        currentFrameItems.Add(sg.Name);

                                        _sxbvUid++;
                                        string sgBlk = $"VIEW_{SanitizeBlockName(sg.Main.ViewName)}_{DateTime.Now.Millisecond}_{_sxbvUid}";
                                        Point3d sgTopLeft = new Point3d(sg.Main.OriginalExtents.MinPoint.X, sg.Main.OriginalExtents.MaxPoint.Y, 0.0);
                                        ObjectId sgDef = CreateBlockFromDatabase(db, tr, sgBlk, sgTopLeft, sg.Main, dbSourceEntities);

                                        double insY = rowTopY_Local - (rowMaxHeight - sgH) * 0.5;
                                        BlockReference sgRef = new BlockReference(new Point3d(currentX, insY, 0.0), sgDef) { ScaleFactors = new Scale3d(sgScale) };
                                        modelSpace.AppendEntity(sgRef);
                                        tr.AddNewlyCreatedDBObject(sgRef, true);
                                        currentSheetPlacedIds.Add(sgRef.ObjectId);

                                        sheetUsedMaxX = Math.Max(sheetUsedMaxX, currentX + sgW);
                                        if (sgH > rowMaxHeight) rowMaxHeight = sgH;
                                        currentX += sgW + config.Dx;
                                    }
                                }
                            }

                            EvaluateBeamLayout(chosen, availW, out sideCols, out reqW, out estH);
                            double nextRowY = rowTopY_Local - rowMaxHeight - rowSeparatorGap;

                            double mainOnlyH = chosen.Main.Height * (config.TargetScale / chosen.Main.SourceScale);
                            double requiredCheckH = config.GroupCluster ? Math.Min(estH, availH) : mainOnlyH;

                            if (nextRowY - requiredCheckH < frameBottomY)
                            {
                                advanceToNewFrame();
                            }
                            else
                            {
                                // Kẻ đường nét đứt ngang chạm thẳng 2 biên Trái - Phải của Khung Rec
                                double sepY = rowTopY_Local - rowMaxHeight - (rowSeparatorGap * 0.5);
                                ObjectId sepId = DrawSeparatorLine(modelSpace, recExactLeftX, recExactRightX, sepY, config.TargetScale);
                                if (!config.CenterX) currentSheetPlacedIds.Add(sepId);

                                // Chốt toàn bộ các vách ngăn đứng của tầng trên nối khít từ trần tầng xuống chạm đúng sepY!
                                flushPendingRowVerticals(sepY);

                                // Tầng mới sẽ lấy chính sepY làm trần (vách đứng tầng dưới sẽ bắt đầu đúng từ sepY!)
                                currentRowCeilingY = sepY;
                                rowTopY_Local = nextRowY;
                                currentX = frameLeftX;
                                rowMaxHeight = 0.0;
                            }
                        }

                        // Ghi nhận vách ngăn đứng giữa 2 cụm dầm đặt cạnh nhau trên cùng 1 tầng (như D2X-04 | D2Y-04 ở Ảnh 4)
                        if (!isFirstInFrame && !needNewRow)
                        {
                            pendingRowVertXs.Add(currentX - (config.Dx * 0.5));
                        }

                        chosen.Placed = true;
                        currentFrameItems.Add(chosen.Name);
                        int placedSoFar = allClusters.Count(c => c.Placed);
                        double pctBeam = 25.0 + (71.0 * placedSoFar / Math.Max(1, allClusters.Count));
                        prog.Report(pctBeam, $"Đang dàn trang dầm {chosen.Name} ({placedSoFar}/{allClusters.Count}) - Tờ {curFrameIdx + 1}...");

                        // 1. VẼ THÂN DẦM CHÍNH
                        double mainScale = config.TargetScale / chosen.Main.SourceScale;
                        double mainW = chosen.Main.Width * mainScale;
                        double mainH = chosen.Main.Height * mainScale;

                        _sxbvUid++;
                        string mainBlkName = $"VIEW_{SanitizeBlockName(chosen.Main.ViewName)}_{DateTime.Now.Millisecond}_{_sxbvUid}";
                        Point3d mTopLeft = new Point3d(chosen.Main.OriginalExtents.MinPoint.X, chosen.Main.OriginalExtents.MaxPoint.Y, 0.0);
                        ObjectId mainDefId = CreateBlockFromDatabase(db, tr, mainBlkName, mTopLeft, chosen.Main, dbSourceEntities);

                        double beamTopY = rowTopY_Local;
                        double remainW = mainW;
                        double segOffset = 0.0;
                        int segIdx = 0;
                        double placedBeamW = 0.0;
                        double effStepBeamW = Math.Max(1000.0, availW - config.Overlap);

                        while (remainW > 1.0)
                        {
                            if (segIdx > 0 && (rowTopY_Local - mainH < frameBottomY))
                            {
                                advanceToNewFrame();
                                currentFrameItems.Add(chosen.Name);
                            }

                            double segClipW = (remainW > availW) ? availW : remainW;
                            Point3d targetPt = new Point3d(currentX - segOffset, rowTopY_Local, 0.0);

                            BlockReference blkRef = new BlockReference(targetPt, mainDefId) { ScaleFactors = new Scale3d(mainScale) };
                            modelSpace.AppendEntity(blkRef);
                            tr.AddNewlyCreatedDBObject(blkRef, true);
                            currentSheetPlacedIds.Add(blkRef.ObjectId);

                            if (mainW > availW + 1.0)
                            {
                                ApplyNativeXClip(tr, blkRef,
                                    new Point3d(currentX, rowTopY_Local - mainH, 0),
                                    new Point3d(currentX + segClipW, rowTopY_Local, 0));
                            }

                            if (segIdx > 0)
                                currentSheetPlacedIds.Add(DrawZigzag(modelSpace, currentX, rowTopY_Local, rowTopY_Local - mainH, config.TargetScale));
                            if (remainW > availW + 1.0)
                                currentSheetPlacedIds.Add(DrawZigzag(modelSpace, currentX + segClipW, rowTopY_Local, rowTopY_Local - mainH, config.TargetScale));

                            placedBeamW = segClipW;
                            sheetUsedMaxX = Math.Max(sheetUsedMaxX, currentX + segClipW);
                            sheetUsedMinY = Math.Min(sheetUsedMinY, rowTopY_Local - mainH);

                            if (remainW > availW + 1.0)
                            {
                                remainW -= effStepBeamW;
                                segOffset += effStepBeamW;
                                currentX = frameLeftX;
                                rowTopY_Local -= (mainH + config.Dy);
                                rowMaxHeight = 0.0;
                            }
                            else remainW = 0.0;

                            segIdx++;
                        }

                        // Ô POCKET GÓC PHẢI THÂN DẦM (NHƯ D2X-03 TRONG ẢNH 3):
                        // Vẽ bằng Polyline góc chữ L liền khối: đỉnh chạm thẳng currentRowCeilingY (mép trên Khung Rec), đuôi phải chạm thẳng recExactRightX (mép phải Khung Rec)!
                        if (config.IsOptimized && sideCols == 0 && mainW < availW - 1500.0)
                        {
                            double pocketSepX = currentX + placedBeamW + config.Dx * 0.75;
                            double pocketStartX = pocketSepX + config.Dx * 0.75;
                            double pocketAvailW = frameRightX - pocketStartX;

                            if (pocketAvailW >= 1300.0)
                            {
                                var pocketCandidates = singleSections.Where(s => !s.Placed).ToList();
                                double pCurX = pocketStartX;
                                var placedPocketItems = new List<(double LeftSepX, double BotY)>();
                                double pocketMaxH = mainH;

                                foreach (var sg in pocketCandidates)
                                {
                                    double sgScale = config.TargetScale / sg.Main.SourceScale;
                                    double sgW = sg.Main.Width * sgScale;
                                    double sgH = sg.Main.Height * sgScale;

                                    if (pCurX + sgW <= frameRightX + 1.0 && sgH <= mainH + 220.0)
                                    {
                                        double thisSepX = (placedPocketItems.Count == 0) ? pocketSepX : (pCurX - config.Dx * 0.5);

                                        sg.Placed = true;
                                        currentFrameItems.Add(sg.Name);

                                        _sxbvUid++;
                                        string sgBlk = $"VIEW_{SanitizeBlockName(sg.Main.ViewName)}_{DateTime.Now.Millisecond}_{_sxbvUid}";
                                        Point3d sgTopLeft = new Point3d(sg.Main.OriginalExtents.MinPoint.X, sg.Main.OriginalExtents.MaxPoint.Y, 0.0);
                                        ObjectId sgDef = CreateBlockFromDatabase(db, tr, sgBlk, sgTopLeft, sg.Main, dbSourceEntities);

                                        double insY = beamTopY - Math.Max(0, (mainH - sgH) * 0.5);
                                        BlockReference sgRef = new BlockReference(new Point3d(pCurX, insY, 0.0), sgDef) { ScaleFactors = new Scale3d(sgScale) };
                                        modelSpace.AppendEntity(sgRef);
                                        tr.AddNewlyCreatedDBObject(sgRef, true);
                                        currentSheetPlacedIds.Add(sgRef.ObjectId);

                                        if (sgH > pocketMaxH) pocketMaxH = sgH;
                                        placedPocketItems.Add((thisSepX, insY - sgH));

                                        sheetUsedMaxX = Math.Max(sheetUsedMaxX, pCurX + sgW);
                                        pCurX += sgW + config.Dx;
                                    }
                                }

                                if (placedPocketItems.Count > 0)
                                {
                                    double pocketBotY = beamTopY - pocketMaxH - (config.Dy * 0.5);
                                    // 1. Vẽ khung chữ L liền khối chạm thẳng đỉnh Khung Rec (currentRowCeilingY) và mép phải Khung Rec (recExactRightX)!
                                    currentSheetPlacedIds.Add(DrawPocketLBoundary(modelSpace, pocketSepX, currentRowCeilingY, pocketBotY, recExactRightX, config.TargetScale));

                                    // 2. Nếu trong Pocket nhét được từ 2 mặt cắt đơn trở lên, kẻ vách ngăn giữa chúng nối khít từ currentRowCeilingY xuống pocketBotY
                                    for (int pIdx = 1; pIdx < placedPocketItems.Count; pIdx++)
                                    {
                                        currentSheetPlacedIds.Add(DrawVerticalSeparatorLine(modelSpace, placedPocketItems[pIdx].LeftSepX, currentRowCeilingY, pocketBotY, config.TargetScale));
                                    }
                                }
                            }
                        }

                        // 2. VẼ CÁC MẶT CẮT CON CỦA DẦM CHÍNH
                        double maxSubH = chosen.Subs.Count > 0
                            ? chosen.Subs.Max(s => s.Height * (config.TargetScale / s.SourceScale))
                            : 0.0;

                        double baseSubLeftX = (sideCols > 0 && mainW <= availW + 1.0)
                            ? (currentX + placedBeamW + config.Dx)
                            : frameLeftX;

                        double subStartX = baseSubLeftX;
                        double subStartY;

                        if (sideCols > 0 && mainW <= availW + 1.0)
                        {
                            int totalSubRows = (int)Math.Ceiling((double)chosen.Subs.Count / sideCols);
                            double matrixH = totalSubRows * maxSubH + (totalSubRows - 1) * config.Dy;
                            double beamCenterY = rowTopY_Local - (mainH * 0.5);
                            subStartY = Math.Min(rowTopY_Local, beamCenterY + (matrixH * 0.5));
                        }
                        else
                        {
                            subStartY = rowTopY_Local - mainH - config.Dy;
                        }

                        double actualSubRowH = 0.0;
                        double subEndX = subStartX;
                        int colCounterInMatrix = 0;

                        foreach (var sub in chosen.Subs)
                        {
                            double sScale = config.TargetScale / sub.SourceScale;
                            double sW = sub.Width * sScale;
                            double sH = sub.Height * sScale;

                            bool wrapMatrixCol = (sideCols > 0 && colCounterInMatrix >= sideCols);
                            bool wrapRightEdge = (subStartX > baseSubLeftX + 1.0 && (subStartX + sW > frameRightX + 1.0));

                            if (wrapMatrixCol || wrapRightEdge)
                            {
                                subStartX = baseSubLeftX;
                                subStartY -= (actualSubRowH + config.Dy);
                                actualSubRowH = 0.0;
                                colCounterInMatrix = 0;
                            }

                            if (subStartY - sH < frameBottomY)
                            {
                                advanceToNewFrame();
                                currentFrameItems.Add(chosen.Name);
                                baseSubLeftX = frameLeftX;
                                subStartX = frameLeftX;
                                subStartY = rowTopY_Local;
                                actualSubRowH = 0.0;
                                colCounterInMatrix = 0;
                            }

                            _sxbvUid++;
                            string subBlkName = $"VIEW_{SanitizeBlockName(sub.ViewName)}_{DateTime.Now.Millisecond}_{_sxbvUid}";
                            Point3d sTopLeft = new Point3d(sub.OriginalExtents.MinPoint.X, sub.OriginalExtents.MaxPoint.Y, 0.0);
                            ObjectId sDefId = CreateBlockFromDatabase(db, tr, subBlkName, sTopLeft, sub, dbSourceEntities);

                            Point3d sTargetPt = new Point3d(subStartX, subStartY, 0.0);
                            BlockReference sBlkRef = new BlockReference(sTargetPt, sDefId) { ScaleFactors = new Scale3d(sScale) };
                            modelSpace.AppendEntity(sBlkRef);
                            tr.AddNewlyCreatedDBObject(sBlkRef, true);
                            currentSheetPlacedIds.Add(sBlkRef.ObjectId);

                            sheetUsedMaxX = Math.Max(sheetUsedMaxX, subStartX + sW);
                            sheetUsedMinY = Math.Min(sheetUsedMinY, subStartY - sH);

                            subStartX += sW + config.Dx;
                            if (subStartX > subEndX) subEndX = subStartX;
                            if (sH > actualSubRowH) actualSubRowH = sH;
                            colCounterInMatrix++;
                        }

                        // 3. CẬP NHẬT CON TRỎ HÀNG HIỆN TẠI
                        if (sideCols > 0 && mainW <= availW + 1.0)
                        {
                            currentX = (chosen.Subs.Count > 0) ? subEndX : (currentX + placedBeamW + config.Dx);
                            double subBottom = (chosen.Subs.Count > 0) ? (subStartY - actualSubRowH) : (rowTopY_Local - mainH);
                            double usedH = Math.Max(mainH, rowTopY_Local - subBottom);
                            if (usedH > rowMaxHeight) rowMaxHeight = usedH;
                        }
                        else
                        {
                            double bottomY = (chosen.Subs.Count > 0) ? (subStartY - actualSubRowH) : (rowTopY_Local - mainH);
                            double totalThisH = rowTopY_Local - bottomY;
                            if (totalThisH > rowMaxHeight) rowMaxHeight = totalThisH;
                            currentX = frameRightX + 100.0;
                        }

                        isFirstInFrame = false;
                    }

                    // -------------------------------------------------------------
                    // PHẦN B: BỐ TRÍ CÁC DẦM MẶT CẮT ĐƠN CÒN LẠI (KHÉP KÍN LƯỚI Ô CHẠM KHUNG REC)
                    // -------------------------------------------------------------
                    var remainingSingles = singleSections.Where(s => !s.Placed).ToList();
                    if (remainingSingles.Count > 0)
                    {
                        double maxSecW = remainingSingles.Max(s => s.Main.Width * (config.TargetScale / s.Main.SourceScale));
                        double maxSecH = remainingSingles.Max(s => s.Main.Height * (config.TargetScale / s.Main.SourceScale));

                        int gridCols = Math.Max(3, Math.Min(10, (int)Math.Floor(availW / (maxSecW + config.Dx))));
                        if (availW < 22000 && gridCols > 5) gridCols = 5;

                        // Chia lưới dựa trên toàn bộ bề rộng Khung Rec (recExactLeftX -> recExactRightX) để các ô khít sát viền Rec!
                        double cellW = scaledRecW / gridCols;
                        double cellH = maxSecH + Math.Max(180.0, config.Dy);

                        double currentCellTopBoundY;
                        if (!isFirstInFrame)
                        {
                            double sepY = rowTopY_Local - rowMaxHeight - (rowSeparatorGap * 0.5);
                            if (sepY - cellH < recExactBotY)
                            {
                                advanceToNewFrame();
                                currentCellTopBoundY = recExactTopY;
                            }
                            else
                            {
                                DrawSeparatorLine(modelSpace, recExactLeftX, recExactRightX, sepY, config.TargetScale);
                                // Chốt toàn bộ vách ngăn đứng của tầng dầm ngay phía trên chạm khít xuống sepY!
                                flushPendingRowVerticals(sepY);
                                currentCellTopBoundY = sepY;
                            }
                        }
                        else
                        {
                            currentCellTopBoundY = recExactTopY;
                        }

                        double currentCellBottomY = currentCellTopBoundY - cellH;
                        int currentSlot = 0;

                        for (int idx = 0; idx < remainingSingles.Count; idx++)
                        {
                            var cluster = remainingSingles[idx];
                            double secScale = config.TargetScale / cluster.Main.SourceScale;
                            double secW = cluster.Main.Width * secScale;
                            double secH = cluster.Main.Height * secScale;

                            if (currentSlot >= gridCols)
                            {
                                DrawSeparatorLine(modelSpace, recExactLeftX, recExactRightX, currentCellBottomY, config.TargetScale);

                                double nextCellTopY = currentCellBottomY; // Nối liền lưới ô tầng dưới ngay tại đường kẻ ngang này (không tạo khe hở kép!)
                                double nextCellBottomY = nextCellTopY - cellH;

                                if (nextCellBottomY < recExactBotY)
                                {
                                    advanceToNewFrame();
                                    currentCellTopBoundY = recExactTopY;
                                    currentCellBottomY = currentCellTopBoundY - cellH;
                                }
                                else
                                {
                                    currentCellTopBoundY = nextCellTopY;
                                    currentCellBottomY = currentCellTopBoundY - cellH;
                                }
                                currentSlot = 0;
                            }

                            cluster.Placed = true;
                            currentFrameItems.Add(cluster.Name);
                            int placedSingleSoFar = allClusters.Count(c => c.Placed);
                            double pctSec = 25.0 + (71.0 * placedSingleSoFar / Math.Max(1, allClusters.Count));
                            prog.Report(pctSec, $"Đang đóng lưới mặt cắt {cluster.Name} ({placedSingleSoFar}/{allClusters.Count}) - Tờ {curFrameIdx + 1}...");

                            // Nếu là hàng ô cuối cùng và chạm gần đáy Khung Rec -> Kéo giãn đáy ô chạm thẳng mép dưới Khung Rec (recExactBotY) luôn cho đẹp!
                            bool isLastRowOnSheet = (currentCellBottomY - cellH < recExactBotY) || (idx + (gridCols - currentSlot) >= remainingSingles.Count);
                            double effectiveBottomBoundY = (isLastRowOnSheet && (currentCellBottomY - recExactBotY) < cellH * 0.45)
                                ? recExactBotY
                                : currentCellBottomY;
                            double effectiveCellH = currentCellTopBoundY - effectiveBottomBoundY;

                            double cellLeftX = recExactLeftX + (currentSlot * cellW);
                            double cellRightX = cellLeftX + cellW;
                            double cellCenterX = cellLeftX + (cellW * 0.5);
                            double cellCenterY = currentCellTopBoundY - (effectiveCellH * 0.5);

                            double insertX = cellCenterX - (secW * 0.5);
                            double insertY = cellCenterY + (secH * 0.5);

                            // Vách ngăn đứng bên trái ô nối thẳng từ đường ngang trên (currentCellTopBoundY) xuống đường ngang dưới (effectiveBottomBoundY)
                            if (currentSlot > 0)
                            {
                                currentSheetPlacedIds.Add(DrawVerticalSeparatorLine(modelSpace, cellLeftX, currentCellTopBoundY, effectiveBottomBoundY, config.TargetScale));
                            }

                            _sxbvUid++;
                            string blkName = $"VIEW_{SanitizeBlockName(cluster.Main.ViewName)}_{DateTime.Now.Millisecond}_{_sxbvUid}";
                            Point3d mTopLeft = new Point3d(cluster.Main.OriginalExtents.MinPoint.X, cluster.Main.OriginalExtents.MaxPoint.Y, 0.0);
                            ObjectId blockDefId = CreateBlockFromDatabase(db, tr, blkName, mTopLeft, cluster.Main, dbSourceEntities);

                            Point3d targetPt = new Point3d(insertX, insertY, 0.0);
                            BlockReference blkRef = new BlockReference(targetPt, blockDefId) { ScaleFactors = new Scale3d(secScale) };
                            modelSpace.AppendEntity(blkRef);
                            tr.AddNewlyCreatedDBObject(blkRef, true);
                            currentSheetPlacedIds.Add(blkRef.ObjectId);

                            sheetUsedMaxX = Math.Max(sheetUsedMaxX, cellRightX);
                            sheetUsedMinY = Math.Min(sheetUsedMinY, effectiveBottomBoundY);

                            if (idx == remainingSingles.Count - 1)
                            {
                                if (currentSlot < gridCols - 1)
                                    currentSheetPlacedIds.Add(DrawVerticalSeparatorLine(modelSpace, cellRightX, currentCellTopBoundY, effectiveBottomBoundY, config.TargetScale));

                                // Chỉ kẻ đường ngang chốt đáy nếu đáy ô chưa trùng với cạnh dưới Khung Rec
                                if (Math.Abs(effectiveBottomBoundY - recExactBotY) > 5.0)
                                    DrawSeparatorLine(modelSpace, recExactLeftX, recExactRightX, effectiveBottomBoundY, config.TargetScale);
                            }

                            currentSlot++;
                            isFirstInFrame = false;
                        }
                    }
                    else
                    {
                        // Nếu tờ cuối không có lưới mặt cắt đơn ở đáy -> Kéo toàn bộ vách ngăn đứng của tầng dầm cuối chạm thẳng xuống cạnh dưới Khung Rec!
                        flushPendingRowVerticals(recExactBotY);
                    }

                    ApplySheetCentering(tr, currentSheetPlacedIds, originRecTop, scaledRecW, scaledRecH, config, sheetUsedMaxX, sheetUsedMinY);
                }

                prog.Report(98.5, "Đang điền khung tên & hoàn thiện bản vẽ...");
                FinalizeTitleBlock(tr, currentFrameBlkId, currentFrameItems, curFrameIdx, config);

                tr.Commit();
                prog.Complete($"Hoàn tất sắp xếp {rawViews.Count} chi tiết vào {curFrameIdx + 1} khung bản vẽ!");
                try { Application.SetSystemVariable("OSMODE", oldOsm); } catch { }
                ed.WriteMessage($"\n>> HOÀN TẤT: Đã sắp xếp tối ưu vào {curFrameIdx + 1} khung bản vẽ ({_frameInfo})!");
            }
        }

        /// <summary>
        /// Căn giữa đối xứng nội dung trên từng tờ bản vẽ theo phương X / Y khi người dùng tích chọn trên Form
        /// </summary>
        private static void ApplySheetCentering(
            Transaction tr, List<ObjectId> placedIds, Point3d recTopLeft,
            double scaledRecW, double scaledRecH, LayoutConfig config,
            double usedMaxX, double usedMinY)
        {
            if ((!config.CenterX && !config.CenterY) || placedIds.Count == 0) return;

            double startX = recTopLeft.X + config.Dx;
            double startY = recTopLeft.Y - config.Dy;
            double availW = scaledRecW - (2.0 * config.Dx);
            double availH = scaledRecH - (2.0 * config.Dy);

            double contentW = Math.Max(0, usedMaxX - startX);
            double contentH = Math.Max(0, startY - usedMinY);

            double shiftX = (config.CenterX && contentW < availW) ? ((availW - contentW) * 0.5) : 0.0;
            double shiftY = (config.CenterY && contentH < availH) ? -((availH - contentH) * 0.5) : 0.0;

            if (Math.Abs(shiftX) < 1.0 && Math.Abs(shiftY) < 1.0) return;

            Matrix3d moveMat = Matrix3d.Displacement(new Vector3d(shiftX, shiftY, 0));
            foreach (ObjectId id in placedIds.Distinct())
            {
                if (tr.GetObject(id, OpenMode.ForWrite) is Entity ent)
                {
                    // Đường phân cách ngang chạy chạm 2 biên khung thì chỉ dịch theo Y, không dịch theo X
                    if (ent is Line ln && ln.Layer == "SXBV_PhanCach" && Math.Abs(ln.StartPoint.Y - ln.EndPoint.Y) < 0.1)
                    {
                        if (Math.Abs(shiftY) >= 1.0)
                            ent.TransformBy(Matrix3d.Displacement(new Vector3d(0, shiftY, 0)));
                    }
                    else
                    {
                        ent.TransformBy(moveMat);
                    }
                }
            }
        }

        private static List<Entity> CollectSourceEntitiesInRegion(Database db, Transaction tr, Extents3d region)
        {
            var list = new List<Entity>();
            BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            double minX = region.MinPoint.X - 200.0;
            double maxX = region.MaxPoint.X + 200.0;
            double minY = region.MinPoint.Y - 200.0;
            double maxY = region.MaxPoint.Y + 200.0;

            foreach (ObjectId id in ms)
            {
                if (_activeBoundIds.Contains(id)) continue;
                if (!(tr.GetObject(id, OpenMode.ForRead) is Entity ent)) continue;
                if (!ent.Visible) continue;
                if (ent.Layer.Equals("Khungbao_NoPrint", StringComparison.OrdinalIgnoreCase) ||
                    ent.Layer.Equals("SXBV_PhanCach", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    Extents3d ext = ent.GeometricExtents;
                    if (ext.MaxPoint.X < minX || ext.MinPoint.X > maxX ||
                        ext.MaxPoint.Y < minY || ext.MinPoint.Y > maxY)
                        continue;
                    list.Add(ent);
                }
                catch { }
            }
            return list;
        }

        private static ObjectId CreateBlockFromDatabase(
            Database db, Transaction tr, string blkName, Point3d boundTopLeft,
            ViewBoundInfo view, List<Entity> sourcePool)
        {
            BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForWrite);
            BlockTableRecord btr = new BlockTableRecord
            {
                Name = blkName,
                Origin = Point3d.Origin
            };

            ObjectId btrId = bt.Add(btr);
            tr.AddNewlyCreatedDBObject(btr, true);

            Extents3d vBox = view.OriginalExtents;
            double minX = vBox.MinPoint.X - 10.0;
            double maxX = vBox.MaxPoint.X + 10.0;
            double minY = vBox.MinPoint.Y - 10.0;
            double maxY = vBox.MaxPoint.Y + 10.0;
            double maxAllowedW = view.Width + 300.0;
            double maxAllowedH = view.Height + 300.0;

            ObjectIdCollection idsToClone = new ObjectIdCollection();

            for (int i = 0; i < sourcePool.Count; i++)
            {
                Entity ent = sourcePool[i];
                if (ent.ObjectId == view.PolyId || _activeBoundIds.Contains(ent.ObjectId)) continue;

                Extents3d eBox;
                try { eBox = ent.GeometricExtents; }
                catch { continue; }

                double eCx = (eBox.MinPoint.X + eBox.MaxPoint.X) * 0.5;
                double eCy = (eBox.MinPoint.Y + eBox.MaxPoint.Y) * 0.5;

                if (eCx < minX || eCx > maxX || eCy < minY || eCy > maxY) continue;
                if ((eBox.MaxPoint.X - eBox.MinPoint.X) > maxAllowedW ||
                    (eBox.MaxPoint.Y - eBox.MinPoint.Y) > maxAllowedH)
                    continue;

                idsToClone.Add(ent.ObjectId);
            }

            if (idsToClone.Count == 0) return btrId;

            IdMapping idMap = new IdMapping();
            db.DeepCloneObjects(idsToClone, btrId, idMap, false);

            // Chốt phẳng Z = 0 tuyệt đối cho vector dịch chuyển để Dim không bị trượt cao độ 3D
            Point3d cleanTopLeft = new Point3d(boundTopLeft.X, boundTopLeft.Y, 0.0);
            Matrix3d shiftToOrigin = Matrix3d.Displacement(Point3d.Origin - cleanTopLeft);

            var clonedDims = new List<Dimension>();
            var clonedIdSet = new HashSet<ObjectId>();

            foreach (IdPair pair in idMap)
            {
                if (pair.IsCloned && pair.Value != ObjectId.Null)
                    clonedIdSet.Add(pair.Value);
            }

            // PHA 1: Ngắt sạch liên kết DimAssoc + PersistentReactor ngoại lai TRƯỚC khi Transform
            foreach (IdPair pair in idMap)
            {
                if (!pair.IsPrimary || !pair.IsCloned) continue;
                if (!(tr.GetObject(pair.Value, OpenMode.ForWrite) is Entity clonedEnt)) continue;

                if (clonedEnt is Dimension dim)
                {
                    StripDimensionAssociativity(tr, dim, clonedIdSet);
                    clonedDims.Add(dim);
                }

                clonedEnt.TransformBy(shiftToOrigin);
            }

            // PHA 2: Sau khi TOÀN BỘ hình học đã yên vị tại gốc (0,0,0), ép tạo lại khối đồ họa *D cho từng Dim
            // (Tương đương chính xác thao tác mở REFEDIT rồi Save đóng lại của anh!)
            foreach (Dimension dim in clonedDims)
            {
                try
                {
                    dim.UpgradeOpen();
                    // Khóa TextPosition của Dim để khi mở lại bản vẽ chữ số Dim cũng không tự nhảy
                    dim.UsingDefaultTextPosition = dim.UsingDefaultTextPosition;
                    dim.RecordGraphicsModified(true);
                    dim.RecomputeDimensionBlock(true);
                }
                catch { }
            }

            return btrId;
        }

        private static void StripDimensionAssociativity(Transaction tr, Dimension dim, HashSet<ObjectId> internalBlockIds)
        {
            // 1. Xóa ACAD_DIMASSOC trong ExtensionDictionary của Dimension
            try
            {
                ObjectId dictId = dim.ExtensionDictionary;
                if (dictId != ObjectId.Null && !dictId.IsErased)
                {
                    if (tr.GetObject(dictId, OpenMode.ForWrite) is DBDictionary extDict && extDict.Contains("ACAD_DIMASSOC"))
                    {
                        ObjectId assocId = extDict.GetAt("ACAD_DIMASSOC");
                        extDict.Remove("ACAD_DIMASSOC");
                        if (assocId != ObjectId.Null && !assocId.IsErased)
                        {
                            DBObject assocObj = tr.GetObject(assocId, OpenMode.ForWrite, false, true);
                            if (assocObj != null) assocObj.Erase(true);
                        }
                    }
                }
            }
            catch { }

            // 2. Mở trực tiếp các đối tượng Reactor DimAssoc ngoại lai và Erase() chúng
            // (Lưu ý: Chỉ xóa đối tượng phi hình học như DimAssoc/Action, KHÔNG xóa nhầm Entity gốc ngoài ModelSpace!)
            try
            {
                ObjectIdCollection reactors = dim.GetPersistentReactorIds();
                if (reactors != null && reactors.Count > 0)
                {
                    foreach (ObjectId rId in reactors)
                    {
                        if (rId == ObjectId.Null || rId.IsErased || internalBlockIds.Contains(rId)) continue;

                        DBObject reactorObj = tr.GetObject(rId, OpenMode.ForRead, false, true);
                        // Tuyệt đối không xóa Entity hoặc BlockTableRecord gốc trên bản vẽ
                        if (reactorObj == null || reactorObj is Entity || reactorObj is SymbolTableRecord || reactorObj is DBDictionary)
                            continue;

                        string rxName = reactorObj.GetRXClass()?.Name ?? "";
                        if (rxName.IndexOf("DimAssoc", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            rxName.IndexOf("Assoc", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            reactorObj.UpgradeOpen();
                            reactorObj.Erase(true);
                        }
                    }
                }
            }
            catch { }
        }

        private static string SanitizeBlockName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "VIEW";
            return Regex.Replace(raw, @"[^A-Za-z0-9_\-]", "_");
        }

        private static string NaturalSortKey(string name)
        {
            return Regex.Replace(name ?? "", @"\d+", m => m.Value.PadLeft(6, '0'));
        }

        private static void FinalizeTitleBlock(Transaction tr, ObjectId blkId, List<string> items, int frameIndex, LayoutConfig config)
        {
            if (blkId == ObjectId.Null) return;
            BlockReference blk = tr.GetObject(blkId, OpenMode.ForWrite) as BlockReference;
            if (blk == null) return;

            var distinctNames = items.Distinct().ToList();
            string line2Content = string.Join(config.SeparatorChar, distinctNames);

            string line1Content = "CHI TIẾT KẾT CẤU";
            var beamList = config.BeamPrefixes.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var colList = config.ColumnPrefixes.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);

            bool hasBeam = distinctNames.Any(n => beamList.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase)));
            bool hasCol = distinctNames.Any(n => colList.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase)));

            if (hasBeam && !hasCol) line1Content = "CHI TIẾT DẦM";
            else if (!hasBeam && hasCol) line1Content = "CHI TIẾT CỘT";
            else if (hasBeam && hasCol) line1Content = "CHI TIẾT DẦM - CỘT";

            string sheetNo = "";
            if (config.AutoNumbering && !string.IsNullOrEmpty(config.SheetStartIndex))
            {
                if (int.TryParse(config.SheetStartIndex, out int startVal))
                {
                    int curVal = startVal + frameIndex;
                    string formatStr = new string('0', config.SheetStartIndex.Length);
                    sheetNo = $"{config.SheetPrefix}{curVal.ToString(formatStr)}{config.SheetSuffix}";
                }
            }

            foreach (ObjectId attId in blk.AttributeCollection)
            {
                if (!(tr.GetObject(attId, OpenMode.ForWrite) is AttributeReference att)) continue;

                TextStyleTableRecord ts = tr.GetObject(att.TextStyleId, OpenMode.ForRead) as TextStyleTableRecord;
                int encoding = (config.FontMode == 0) ? EncodingConverter.DetectEncoding(ts, att.TextString) : config.FontMode;

                if (config.AutoFillTitle && att.Tag.Equals(config.TagLine1, StringComparison.OrdinalIgnoreCase))
                    att.TextString = EncodingConverter.Convert(line1Content, encoding);
                else if (config.AutoFillTitle && att.Tag.Equals(config.TagLine2, StringComparison.OrdinalIgnoreCase))
                    att.TextString = EncodingConverter.Convert(line2Content, encoding);
                else if (config.AutoNumbering && !string.IsNullOrEmpty(sheetNo) && att.Tag.Equals(config.TagSheetNo, StringComparison.OrdinalIgnoreCase))
                    att.TextString = sheetNo;
            }
        }

        private static ObjectId SpawnFrameNative(Editor ed, int frameIdx, Point3d startPt, double stepX, double scaleFactor)
        {
            Database db = ed.Document.Database;
            Transaction tr = db.TransactionManager.TopTransaction;
            if (tr == null || _sampleFrameBlockId == ObjectId.Null) return ObjectId.Null;

            BlockReference sampleBlk = tr.GetObject(_sampleFrameBlockId, OpenMode.ForRead) as BlockReference;
            if (sampleBlk == null) return ObjectId.Null;

            BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

            Point3d destRecTop = new Point3d(startPt.X + (frameIdx * stepX), startPt.Y, 0.0);
            Vector3d delta = (_sampleFrameInsPt - _sampleRecTopLeft) * scaleFactor;
            Point3d targetFrameIns = destRecTop + delta;

            // Sao chép trực tiếp trong Database và nhân tỷ lệ bằng Ma trận -> Nhanh gấp 20 lần ed.Command("._copy")!
            ObjectIdCollection col = new ObjectIdCollection { _sampleFrameBlockId };
            IdMapping map = new IdMapping();
            db.DeepCloneObjects(col, ms.ObjectId, map, false);

            IdPair pair = map[_sampleFrameBlockId];
            if (!pair.IsCloned || pair.Value == ObjectId.Null) return ObjectId.Null;

            BlockReference newFrame = tr.GetObject(pair.Value, OpenMode.ForWrite) as BlockReference;
            if (newFrame != null)
            {
                if (Math.Abs(scaleFactor - 1.0) > 0.0001)
                {
                    newFrame.TransformBy(Matrix3d.Scaling(scaleFactor, _sampleFrameInsPt));
                }
                newFrame.TransformBy(Matrix3d.Displacement(targetFrameIns - _sampleFrameInsPt));
                return newFrame.ObjectId;
            }
            return ObjectId.Null;
        }

        /// <summary>
        /// Cắt XCLIP trực tiếp bằng SpatialFilter API (thay thế hoàn toàn ed.Command("._xclip") gây đơ máy yếu)
        /// </summary>
        private static void ApplyNativeXClip(Transaction tr, BlockReference blkRef, Point3d ptMinWorld, Point3d ptMaxWorld)
        {
            try
            {
                // Chuyển hộp cắt từ World Space về hệ toạ độ nội bộ của BlockReference
                Matrix3d worldToBlock = blkRef.BlockTransform.Inverse();
                Point3d p1 = ptMinWorld.TransformBy(worldToBlock);
                Point3d p2 = ptMaxWorld.TransformBy(worldToBlock);

                Point2dCollection clipPts = new Point2dCollection
                {
                    new Point2d(Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y)),
                    new Point2d(Math.Max(p1.X, p2.X), Math.Max(p1.Y, p2.Y))
                };

                SpatialFilterDefinition filterDef = new SpatialFilterDefinition(
                    clipPts,
                    Vector3d.ZAxis,
                    0.0,
                    double.PositiveInfinity,
                    double.NegativeInfinity,
                    true);

                SpatialFilter filter = new SpatialFilter { Definition = filterDef };

                // Khởi tạo ExtensionDictionary -> ACAD_FILTER -> SPATIAL trực tiếp trong Database
                blkRef.UpgradeOpen();
                if (blkRef.ExtensionDictionary == ObjectId.Null)
                {
                    blkRef.CreateExtensionDictionary();
                }

                DBDictionary extDict = (DBDictionary)tr.GetObject(blkRef.ExtensionDictionary, OpenMode.ForWrite);
                DBDictionary filterDict;

                if (extDict.Contains("ACAD_FILTER"))
                {
                    filterDict = (DBDictionary)tr.GetObject(extDict.GetAt("ACAD_FILTER"), OpenMode.ForWrite);
                }
                else
                {
                    filterDict = new DBDictionary();
                    extDict.SetAt("ACAD_FILTER", filterDict);
                    tr.AddNewlyCreatedDBObject(filterDict, true);
                }

                filterDict.SetAt("SPATIAL", filter);
                tr.AddNewlyCreatedDBObject(filter, true);
            }
            catch { }
        }

        private static ObjectId DrawZigzag(BlockTableRecord btr, double x, double yTop, double yBot, double scaleFactor)
        {
            double h = yTop - yBot;
            double midY = yBot + (h / 2.0);
            double zigW = 1.5 * scaleFactor;
            double zigH = 1.5 * scaleFactor;

            Polyline pl = new Polyline();
            pl.AddVertexAt(0, new Point2d(x, yTop), 0, 0, 0);
            pl.AddVertexAt(1, new Point2d(x, midY + zigH), 0, 0, 0);
            pl.AddVertexAt(2, new Point2d(x + zigW, midY + zigH), 0, 0, 0);
            pl.AddVertexAt(3, new Point2d(x - zigW, midY - zigH), 0, 0, 0);
            pl.AddVertexAt(4, new Point2d(x, midY - zigH), 0, 0, 0);
            pl.AddVertexAt(5, new Point2d(x, yBot), 0, 0, 0);
            pl.Layer = "0"; pl.ColorIndex = 8;

            ObjectId id = btr.AppendEntity(pl);
            btr.Database.TransactionManager.TopTransaction.AddNewlyCreatedDBObject(pl, true);
            return id;
        }

        private static ObjectId DrawHorizontalZigzag(BlockTableRecord btr, double xLeft, double xRight, double y, double scaleFactor)
        {
            double w = xRight - xLeft;
            double midX = xLeft + (w / 2.0);
            double zigW = 1.5 * scaleFactor;
            double zigH = 1.5 * scaleFactor;

            Polyline pl = new Polyline();
            pl.AddVertexAt(0, new Point2d(xLeft, y), 0, 0, 0);
            pl.AddVertexAt(1, new Point2d(midX - zigW, y), 0, 0, 0);
            pl.AddVertexAt(2, new Point2d(midX - zigW, y + zigH), 0, 0, 0);
            pl.AddVertexAt(3, new Point2d(midX + zigW, y - zigH), 0, 0, 0);
            pl.AddVertexAt(4, new Point2d(midX + zigW, y), 0, 0, 0);
            pl.AddVertexAt(5, new Point2d(xRight, y), 0, 0, 0);
            pl.Layer = "0"; pl.ColorIndex = 8;

            ObjectId id = btr.AppendEntity(pl);
            btr.Database.TransactionManager.TopTransaction.AddNewlyCreatedDBObject(pl, true);
            return id;
        }

        private static ObjectId DrawSeparatorLine(BlockTableRecord btr, double xMin, double xMax, double y, double targetScale)
        {
            Database db = btr.Database;
            double currentLts = db.Ltscale > 0 ? db.Ltscale : 1.0;
            double calculatedScale = (targetScale * 15.0) / currentLts;

            Line line = new Line(new Point3d(xMin, y, 0), new Point3d(xMax, y, 0))
            {
                Layer = "SXBV_PhanCach",
                Linetype = "HIDDEN",
                LinetypeScale = calculatedScale
            };
            ObjectId id = btr.AppendEntity(line);
            btr.Database.TransactionManager.TopTransaction.AddNewlyCreatedDBObject(line, true);
            return id;
        }

        private static ObjectId DrawVerticalSeparatorLine(BlockTableRecord btr, double x, double yTop, double yBot, double targetScale)
        {
            Database db = btr.Database;
            double currentLts = db.Ltscale > 0 ? db.Ltscale : 1.0;
            double calculatedScale = (targetScale * 15.0) / currentLts;

            double actualTop = Math.Max(yTop, yBot);
            double actualBot = Math.Min(yTop, yBot);

            Line line = new Line(new Point3d(x, actualTop, 0), new Point3d(x, actualBot, 0))
            {
                Layer = "SXBV_PhanCach",
                Linetype = "HIDDEN",
                LinetypeScale = calculatedScale
            };
            ObjectId id = btr.AppendEntity(line);
            btr.Database.TransactionManager.TopTransaction.AddNewlyCreatedDBObject(line, true);
            return id;
        }

        /// <summary>
        /// Vẽ đường biên góc chữ L khép kín cho ô Pocket góc phải:
        /// Đỉnh chạm biên trên Khung Rec (hoặc nét ngang tầng trên), góc dưới nối khít, đuôi phải chạm sát mép phải Khung Rec!
        /// </summary>
        private static ObjectId DrawPocketLBoundary(BlockTableRecord btr, double xLeft, double yTopBound, double yCornerBot, double xRecRightBound, double targetScale)
        {
            Database db = btr.Database;
            double currentLts = db.Ltscale > 0 ? db.Ltscale : 1.0;
            double calculatedScale = (targetScale * 15.0) / currentLts;

            Polyline pl = new Polyline();
            pl.AddVertexAt(0, new Point2d(xLeft, yTopBound), 0, 0, 0);
            pl.AddVertexAt(1, new Point2d(xLeft, yCornerBot), 0, 0, 0);
            pl.AddVertexAt(2, new Point2d(xRecRightBound, yCornerBot), 0, 0, 0);
            pl.Layer = "SXBV_PhanCach";
            pl.Linetype = "HIDDEN";
            pl.LinetypeScale = calculatedScale;

            ObjectId id = btr.AppendEntity(pl);
            btr.Database.TransactionManager.TopTransaction.AddNewlyCreatedDBObject(pl, true);
            return id;
        }

        private static bool IsValidOuterFrameCandidate(Polyline p)
        {
            try
            {
                Extents3d ext = p.GeometricExtents;
                return (ext.MaxPoint.X - ext.MinPoint.X) >= 450.0 && (ext.MaxPoint.Y - ext.MinPoint.Y) >= 450.0;
            }
            catch { return false; }
        }

        private static bool IsStrictlyInside(Extents3d inner, Extents3d outer)
        {
            return inner.MinPoint.X >= outer.MinPoint.X - 1.0 &&
                   inner.MaxPoint.X <= outer.MaxPoint.X + 1.0 &&
                   inner.MinPoint.Y >= outer.MinPoint.Y - 1.0 &&
                   inner.MaxPoint.Y <= outer.MaxPoint.Y + 1.0 &&
                   ((outer.MaxPoint.X - outer.MinPoint.X) > (inner.MaxPoint.X - inner.MinPoint.X) + 5.0 ||
                    (outer.MaxPoint.Y - outer.MinPoint.Y) > (inner.MaxPoint.Y - inner.MinPoint.Y) + 5.0);
        }

        private static void EnsureLayer(Database db, Transaction tr, string layerName, short colorIndex, string lineType, LineWeight lw, bool isPlottable = true)
        {
            LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            LinetypeTable ltt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);

            if (!ltt.Has(lineType))
            {
                try { db.LoadLineTypeFile(lineType, "acad.lin"); }
                catch { }
            }

            ObjectId ltypeId = ltt.Has(lineType) ? ltt[lineType] : db.ContinuousLinetype;

            if (!lt.Has(layerName))
            {
                lt.UpgradeOpen();
                LayerTableRecord ltr = new LayerTableRecord
                {
                    Name = layerName,
                    Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, colorIndex),
                    LinetypeObjectId = ltypeId,
                    LineWeight = lw,
                    IsPlottable = isPlottable
                };
                lt.Add(ltr);
                tr.AddNewlyCreatedDBObject(ltr, true);
            }
            else
            {
                LayerTableRecord ltr = (LayerTableRecord)tr.GetObject(lt[layerName], OpenMode.ForWrite);
                ltr.LinetypeObjectId = ltypeId;
            }
        }
    }

    internal static class ViewBoundInfoExtensions
    {
        public static ObjectId ObjectIdSafe(this ViewBoundInfo v) => v?.PolyId ?? ObjectId.Null;
    }
}