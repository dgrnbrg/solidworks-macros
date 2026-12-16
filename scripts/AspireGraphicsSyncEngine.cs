using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidWorksMacros.AspireSync
{
    public class StlBounds
    {
        public double MinX, MinY, MinZ;
        public double MaxX, MaxY, MaxZ;
        public uint TriangleCount;
        public List<StlBounds> Islands = new List<StlBounds>();

        public double SpanX { get { return MaxX - MinX; } }
        public double SpanY { get { return MaxY - MinY; } }
        public double SpanZ { get { return MaxZ - MinZ; } }
        public double MidX { get { return 0.5 * (MinX + MaxX); } }
        public double MidY { get { return 0.5 * (MinY + MaxY); } }
        public double MidZ { get { return 0.5 * (MinZ + MaxZ); } }
    }

    public class SubBodyBBoxReport
    {
        public string Name;
        public bool Visible;
        public double[] MinIn;
        public double[] MaxIn;
        public double[] SpanIn;
    }

    public class ContainerBBoxReport
    {
        public string ContainerName;
        public string FeatureType;
        public bool Suppressed;
        public int SubBodyCount;
        public int VisibleCount;
        public double[] MinIn;
        public double[] MaxIn;
        public double[] SpanIn;
        public List<SubBodyBBoxReport> SubBodies = new List<SubBodyBBoxReport>();
    }

    public class StlFileReport
    {
        public string FileName;
        public string FullPath;
        public long FileBytes;
        public uint TriangleCount;
        public double[] MinIn;
        public double[] MaxIn;
        public double[] SpanIn;
        public int IslandCount;
        public string MappedZone;
    }

    public class ZoneSyncResult
    {
        public string FileName;
        public string ContainerName;
        public string AlignmentMode;
        public string Status;
        public string Message;
        public uint TriangleCount;
        public int SubBodyCount;
        public double[] ExpectedMinIn;
        public double[] ExpectedMaxIn;
        public double[] ActualMinIn;
        public double[] ActualMaxIn;
        public double MaxDeviationIn;
    }

    public class SyncRunReport
    {
        public string Status;
        public string PartPath;
        public string ExportDir;
        public string BackupPath;
        public bool DryRun;
        public bool InspectOnly;
        public bool RetextureOnly;
        public bool Saved;
        public string TextureModeUsed;
        public int PanelStripsCount;
        public int MaterialsAppliedCount;
        public int HorizBodiesTextured;
        public int VertBodiesTextured;
        public int SolidSingleTextured;
        public int SolidGlueUpsTextured;
        public int DeletedContainersCount;
        public int OrphanedMaterialsDeleted;
        public List<ContainerBBoxReport> GraphicsBodies = new List<ContainerBBoxReport>();
        public List<StlFileReport> StlFiles = new List<StlFileReport>();
        public List<ZoneSyncResult> ZoneResults = new List<ZoneSyncResult>();
        public List<string> UnmappedFiles = new List<string>();
        public List<string> Warnings = new List<string>();
        public string Error;
    }

    public static class BinaryStlProcessor
    {
        public static StlBounds ScanStl(string path, double islandGapIn)
        {
            byte[] buf = new byte[50 * 4096];
            StlBounds total = new StlBounds();
            total.MinX = total.MinY = total.MinZ = double.MaxValue;
            total.MaxX = total.MaxY = total.MaxZ = double.MinValue;

            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
            using (BinaryReader br = new BinaryReader(fs))
            {
                if (fs.Length < 84) throw new InvalidDataException("STL file too small: " + path);
                br.ReadBytes(80);
                uint triCount = br.ReadUInt32();
                if (84L + (long)triCount * 50L != fs.Length)
                {
                    throw new InvalidDataException("Only binary STL files are supported (size mismatch on '" + Path.GetFileName(path) + "').");
                }
                total.TriangleCount = triCount;

                uint rem = triCount;
                while (rem > 0)
                {
                    int batch = (int)Math.Min(rem, 4096u);
                    int need = batch * 50;
                    int got = 0;
                    while (got < need)
                    {
                        int r = fs.Read(buf, got, need - got);
                        if (r <= 0) break;
                        got += r;
                    }
                    for (int t = 0; t < batch; t++)
                    {
                        int off = t * 50 + 12;
                        for (int v = 0; v < 3; v++)
                        {
                            double vx = BitConverter.ToSingle(buf, off);
                            double vy = BitConverter.ToSingle(buf, off + 4);
                            double vz = BitConverter.ToSingle(buf, off + 8);
                            if (vx < total.MinX) total.MinX = vx; if (vx > total.MaxX) total.MaxX = vx;
                            if (vy < total.MinY) total.MinY = vy; if (vy > total.MaxY) total.MaxY = vy;
                            if (vz < total.MinZ) total.MinZ = vz; if (vz > total.MaxZ) total.MaxZ = vz;
                            off += 12;
                        }
                    }
                    rem -= (uint)batch;
                }
            }

            if (total.TriangleCount == 0)
            {
                total.MinX = total.MinY = total.MinZ = 0;
                total.MaxX = total.MaxY = total.MaxZ = 0;
                return total;
            }

            // Detect Y-islands using 0.1" buckets
            double bucketSize = 0.1;
            int nBuckets = Math.Max(1, (int)Math.Ceiling((total.MaxY - total.MinY) / bucketSize) + 2);
            bool[] occupied = new bool[nBuckets];

            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
            using (BinaryReader br = new BinaryReader(fs))
            {
                br.ReadBytes(80);
                uint triCount = br.ReadUInt32();
                uint rem = triCount;
                while (rem > 0)
                {
                    int batch = (int)Math.Min(rem, 4096u);
                    int need = batch * 50;
                    int got = 0;
                    while (got < need)
                    {
                        int r = fs.Read(buf, got, need - got);
                        if (r <= 0) break;
                        got += r;
                    }
                    for (int t = 0; t < batch; t++)
                    {
                        int off = t * 50 + 12;
                        double tMinY = double.MaxValue, tMaxY = double.MinValue;
                        for (int v = 0; v < 3; v++)
                        {
                            double vy = BitConverter.ToSingle(buf, off + 4);
                            if (vy < tMinY) tMinY = vy;
                            if (vy > tMaxY) tMaxY = vy;
                            off += 12;
                        }
                        int b0 = Math.Max(0, Math.Min(nBuckets - 1, (int)Math.Floor((tMinY - total.MinY) / bucketSize)));
                        int b1 = Math.Max(0, Math.Min(nBuckets - 1, (int)Math.Floor((tMaxY - total.MinY) / bucketSize)));
                        for (int b = b0; b <= b1; b++) occupied[b] = true;
                    }
                    rem -= (uint)batch;
                }
            }

            int gapBuckets = Math.Max(1, (int)Math.Round(islandGapIn / bucketSize));
            List<double[]> bands = new List<double[]>();
            int idx = 0;
            while (idx < nBuckets)
            {
                if (!occupied[idx]) { idx++; continue; }
                int startB = idx;
                int endB = idx;
                while (idx < nBuckets)
                {
                    if (occupied[idx]) { endB = idx; idx++; }
                    else
                    {
                        int gap = 0;
                        while (idx + gap < nBuckets && !occupied[idx + gap]) gap++;
                        if (gap >= gapBuckets || idx + gap >= nBuckets) { idx += gap; break; }
                        idx += gap;
                    }
                }
                double yLo = total.MinY + startB * bucketSize - 0.05;
                double yHi = total.MinY + (endB + 1) * bucketSize + 0.05;
                bands.Add(new double[] { yLo, yHi });
            }

            if (bands.Count <= 1)
            {
                StlBounds single = new StlBounds();
                single.MinX = total.MinX; single.MinY = total.MinY; single.MinZ = total.MinZ;
                single.MaxX = total.MaxX; single.MaxY = total.MaxY; single.MaxZ = total.MaxZ;
                single.TriangleCount = total.TriangleCount;
                total.Islands.Add(single);
                return total;
            }

            foreach (double[] band in bands)
            {
                StlBounds ib = new StlBounds();
                ib.MinX = ib.MinY = ib.MinZ = double.MaxValue;
                ib.MaxX = ib.MaxY = ib.MaxZ = double.MinValue;
                total.Islands.Add(ib);
            }

            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
            using (BinaryReader br = new BinaryReader(fs))
            {
                br.ReadBytes(80);
                uint triCount = br.ReadUInt32();
                uint rem = triCount;
                while (rem > 0)
                {
                    int batch = (int)Math.Min(rem, 4096u);
                    int need = batch * 50;
                    int got = 0;
                    while (got < need)
                    {
                        int r = fs.Read(buf, got, need - got);
                        if (r <= 0) break;
                        got += r;
                    }
                    for (int t = 0; t < batch; t++)
                    {
                        int off = t * 50 + 12;
                        double y0 = BitConverter.ToSingle(buf, off + 4);
                        int bandIdx = FindBandIndex(bands, y0);
                        StlBounds ib = total.Islands[bandIdx];
                        ib.TriangleCount++;
                        for (int v = 0; v < 3; v++)
                        {
                            double vx = BitConverter.ToSingle(buf, off);
                            double vy = BitConverter.ToSingle(buf, off + 4);
                            double vz = BitConverter.ToSingle(buf, off + 8);
                            if (vx < ib.MinX) ib.MinX = vx; if (vx > ib.MaxX) ib.MaxX = vx;
                            if (vy < ib.MinY) ib.MinY = vy; if (vy > ib.MaxY) ib.MaxY = vy;
                            if (vz < ib.MinZ) ib.MinZ = vz; if (vz > ib.MaxZ) ib.MaxZ = vz;
                            off += 12;
                        }
                    }
                    rem -= (uint)batch;
                }
            }

            return total;
        }

        private static int FindBandIndex(List<double[]> bands, double y)
        {
            for (int i = 0; i < bands.Count; i++)
            {
                if (y >= bands[i][0] && y <= bands[i][1]) return i;
            }
            int best = 0;
            double bestDist = double.MaxValue;
            for (int i = 0; i < bands.Count; i++)
            {
                double mid = 0.5 * (bands[i][0] + bands[i][1]);
                double d = Math.Abs(y - mid);
                if (d < bestDist) { bestDist = d; best = i; }
            }
            return best;
        }

        public static void WriteTransformedBinaryStl(
            string srcPath,
            string dstPath,
            StlBounds bounds,
            double[,] rot3x3,
            Func<int, double, double, double, double[]> transformVertex)
        {
            double[] minOut, maxOut;
            WriteTransformedBinaryStl(srcPath, dstPath, bounds, rot3x3, transformVertex, out minOut, out maxOut);
        }

        public static void WriteTransformedBinaryStl(
            string srcPath,
            string dstPath,
            StlBounds bounds,
            double[,] rot3x3,
            Func<int, double, double, double, double[]> transformVertex,
            out double[] outMinIn,
            out double[] outMaxIn)
        {
            outMinIn = new double[] { double.MaxValue, double.MaxValue, double.MaxValue };
            outMaxIn = new double[] { double.MinValue, double.MinValue, double.MinValue };
            string dir = Path.GetDirectoryName(dstPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            List<double[]> bands = new List<double[]>();
            foreach (StlBounds ib in bounds.Islands)
            {
                bands.Add(new double[] { ib.MinY - 0.05, ib.MaxY + 0.05 });
            }

            byte[] inBuf = new byte[50 * 4096];
            byte[] outBuf = new byte[50 * 4096];

            using (FileStream fsIn = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
            using (BinaryReader br = new BinaryReader(fsIn))
            using (FileStream fsOut = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (BinaryWriter bw = new BinaryWriter(fsOut))
            {
                br.ReadBytes(80);
                uint triCount = br.ReadUInt32();

                byte[] hdr = new byte[80];
                byte[] msg = Encoding.ASCII.GetBytes("Aligned by AspireGraphicsSyncEngine");
                Array.Copy(msg, hdr, Math.Min(msg.Length, 80));
                bw.Write(hdr);
                bw.Write(triCount);

                uint rem = triCount;
                while (rem > 0)
                {
                    int batch = (int)Math.Min(rem, 4096u);
                    int need = batch * 50;
                    int got = 0;
                    while (got < need)
                    {
                        int r = fsIn.Read(inBuf, got, need - got);
                        if (r <= 0) break;
                        got += r;
                    }

                    for (int t = 0; t < batch; t++)
                    {
                        int off = t * 50;
                        float nx = BitConverter.ToSingle(inBuf, off);
                        float ny = BitConverter.ToSingle(inBuf, off + 4);
                        float nz = BitConverter.ToSingle(inBuf, off + 8);

                        double rnx = rot3x3[0, 0] * nx + rot3x3[0, 1] * ny + rot3x3[0, 2] * nz;
                        double rny = rot3x3[1, 0] * nx + rot3x3[1, 1] * ny + rot3x3[1, 2] * nz;
                        double rnz = rot3x3[2, 0] * nx + rot3x3[2, 1] * ny + rot3x3[2, 2] * nz;
                        double nLen = Math.Sqrt(rnx * rnx + rny * rny + rnz * rnz);
                        if (nLen > 1e-12) { rnx /= nLen; rny /= nLen; rnz /= nLen; }

                        WriteFloat(outBuf, off, (float)rnx);
                        WriteFloat(outBuf, off + 4, (float)rny);
                        WriteFloat(outBuf, off + 8, (float)rnz);

                        float y0 = BitConverter.ToSingle(inBuf, off + 16);
                        int islandIdx = bands.Count <= 1 ? 0 : FindBandIndex(bands, y0);

                        for (int v = 0; v < 3; v++)
                        {
                            int vOff = off + 12 + v * 12;
                            double vx = BitConverter.ToSingle(inBuf, vOff);
                            double vy = BitConverter.ToSingle(inBuf, vOff + 4);
                            double vz = BitConverter.ToSingle(inBuf, vOff + 8);
                            double[] tv = transformVertex(islandIdx, vx, vy, vz);
                            if (tv[0] < outMinIn[0]) outMinIn[0] = tv[0]; if (tv[0] > outMaxIn[0]) outMaxIn[0] = tv[0];
                            if (tv[1] < outMinIn[1]) outMinIn[1] = tv[1]; if (tv[1] > outMaxIn[1]) outMaxIn[1] = tv[1];
                            if (tv[2] < outMinIn[2]) outMinIn[2] = tv[2]; if (tv[2] > outMaxIn[2]) outMaxIn[2] = tv[2];
                            WriteFloat(outBuf, vOff, (float)tv[0]);
                            WriteFloat(outBuf, vOff + 4, (float)tv[1]);
                            WriteFloat(outBuf, vOff + 8, (float)tv[2]);
                        }

                        outBuf[off + 48] = inBuf[off + 48];
                        outBuf[off + 49] = inBuf[off + 49];
                    }

                    fsOut.Write(outBuf, 0, need);
                    rem -= (uint)batch;
                }
            }
        }

        public static void WriteMirroredBackToBackBinaryStl(
            string srcPath,
            string dstPath,
            double zMirrorRaw,
            Func<double, double, double, bool, double[]> transformVertex)
        {
            string dir = Path.GetDirectoryName(dstPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            byte[] inBuf = new byte[50 * 4096];
            byte[] outBuf = new byte[50 * 4096];

            // Pass 1: count kept triangles (exclude internal triangles lying completely on z = zMirrorRaw)
            uint keptCount = 0;
            using (FileStream fsIn = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
            using (BinaryReader br = new BinaryReader(fsIn))
            {
                br.ReadBytes(80);
                uint triCount = br.ReadUInt32();
                uint rem = triCount;
                while (rem > 0)
                {
                    int batch = (int)Math.Min(rem, 4096u);
                    int need = batch * 50;
                    int got = 0;
                    while (got < need)
                    {
                        int r = fsIn.Read(inBuf, got, need - got);
                        if (r <= 0) break;
                        got += r;
                    }
                    for (int t = 0; t < batch; t++)
                    {
                        int off = t * 50;
                        double z0 = BitConverter.ToSingle(inBuf, off + 20);
                        double z1 = BitConverter.ToSingle(inBuf, off + 32);
                        double z2 = BitConverter.ToSingle(inBuf, off + 44);
                        if (!(Math.Abs(z0 - zMirrorRaw) <= 1e-5 && Math.Abs(z1 - zMirrorRaw) <= 1e-5 && Math.Abs(z2 - zMirrorRaw) <= 1e-5))
                        {
                            keptCount++;
                        }
                    }
                    rem -= (uint)batch;
                }
            }

            // Pass 2: write front (+Z) and mirrored back (-Z, swapped v1/v2 winding) triangles
            using (FileStream fsIn = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
            using (BinaryReader br = new BinaryReader(fsIn))
            using (FileStream fsOut = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (BinaryWriter bw = new BinaryWriter(fsOut))
            {
                br.ReadBytes(80);
                uint triCount = br.ReadUInt32();

                byte[] hdr = new byte[80];
                byte[] msg = Encoding.ASCII.GetBytes("Aligned+Mirrored by AspireGraphicsSyncEngine");
                Array.Copy(msg, hdr, Math.Min(msg.Length, 80));
                bw.Write(hdr);
                bw.Write((uint)(keptCount * 2));

                int outIdx = 0;
                uint rem = triCount;
                while (rem > 0)
                {
                    int batch = (int)Math.Min(rem, 4096u);
                    int need = batch * 50;
                    int got = 0;
                    while (got < need)
                    {
                        int r = fsIn.Read(inBuf, got, need - got);
                        if (r <= 0) break;
                        got += r;
                    }

                    for (int t = 0; t < batch; t++)
                    {
                        int off = t * 50;
                        double x0 = BitConverter.ToSingle(inBuf, off + 12);
                        double y0 = BitConverter.ToSingle(inBuf, off + 16);
                        double z0 = BitConverter.ToSingle(inBuf, off + 20);
                        double x1 = BitConverter.ToSingle(inBuf, off + 24);
                        double y1 = BitConverter.ToSingle(inBuf, off + 28);
                        double z1 = BitConverter.ToSingle(inBuf, off + 32);
                        double x2 = BitConverter.ToSingle(inBuf, off + 36);
                        double y2 = BitConverter.ToSingle(inBuf, off + 40);
                        double z2 = BitConverter.ToSingle(inBuf, off + 44);

                        if (Math.Abs(z0 - zMirrorRaw) <= 1e-5 && Math.Abs(z1 - zMirrorRaw) <= 1e-5 && Math.Abs(z2 - zMirrorRaw) <= 1e-5)
                        {
                            continue;
                        }

                        float nx = BitConverter.ToSingle(inBuf, off);
                        float ny = BitConverter.ToSingle(inBuf, off + 4);
                        float nz = BitConverter.ToSingle(inBuf, off + 8);

                        // 1) Front half (original order)
                        int o1 = outIdx * 50;
                        WriteFloat(outBuf, o1, nx);
                        WriteFloat(outBuf, o1 + 4, ny);
                        WriteFloat(outBuf, o1 + 8, nz);
                        double[] f0 = transformVertex(x0, y0, z0, false);
                        double[] f1 = transformVertex(x1, y1, z1, false);
                        double[] f2 = transformVertex(x2, y2, z2, false);
                        WriteFloat(outBuf, o1 + 12, (float)f0[0]); WriteFloat(outBuf, o1 + 16, (float)f0[1]); WriteFloat(outBuf, o1 + 20, (float)f0[2]);
                        WriteFloat(outBuf, o1 + 24, (float)f1[0]); WriteFloat(outBuf, o1 + 28, (float)f1[1]); WriteFloat(outBuf, o1 + 32, (float)f1[2]);
                        WriteFloat(outBuf, o1 + 36, (float)f2[0]); WriteFloat(outBuf, o1 + 40, (float)f2[1]); WriteFloat(outBuf, o1 + 44, (float)f2[2]);
                        outBuf[o1 + 48] = inBuf[off + 48];
                        outBuf[o1 + 49] = inBuf[off + 49];
                        outIdx++;

                        // 2) Mirrored back half (flipped -Z normal, swapped v1/v2 winding)
                        int o2 = outIdx * 50;
                        WriteFloat(outBuf, o2, nx);
                        WriteFloat(outBuf, o2 + 4, ny);
                        WriteFloat(outBuf, o2 + 8, -nz);
                        double[] b0 = transformVertex(x0, y0, z0, true);
                        double[] b1 = transformVertex(x1, y1, z1, true);
                        double[] b2 = transformVertex(x2, y2, z2, true);
                        WriteFloat(outBuf, o2 + 12, (float)b0[0]); WriteFloat(outBuf, o2 + 16, (float)b0[1]); WriteFloat(outBuf, o2 + 20, (float)b0[2]);
                        WriteFloat(outBuf, o2 + 24, (float)b2[0]); WriteFloat(outBuf, o2 + 28, (float)b2[1]); WriteFloat(outBuf, o2 + 32, (float)b2[2]);
                        WriteFloat(outBuf, o2 + 36, (float)b1[0]); WriteFloat(outBuf, o2 + 40, (float)b1[1]); WriteFloat(outBuf, o2 + 44, (float)b1[2]);
                        outBuf[o2 + 48] = inBuf[off + 48];
                        outBuf[o2 + 49] = inBuf[off + 49];
                        outIdx++;

                        if (outIdx >= 4094)
                        {
                            fsOut.Write(outBuf, 0, outIdx * 50);
                            outIdx = 0;
                        }
                    }
                    rem -= (uint)batch;
                }
                if (outIdx > 0)
                {
                    fsOut.Write(outBuf, 0, outIdx * 50);
                }
            }
        }

        private static void WriteFloat(byte[] buf, int offset, float val)
        {
            byte[] b = BitConverter.GetBytes(val);
            buf[offset] = b[0];
            buf[offset + 1] = b[1];
            buf[offset + 2] = b[2];
            buf[offset + 3] = b[3];
        }
    }

    public static class GraphicsBoundingBoxInspector
    {
        private const double MetersPerInch = 0.0254;

        public static List<ContainerBBoxReport> Inspect(IModelDoc2 doc)
        {
            List<ContainerBBoxReport> list = new List<ContainerBBoxReport>();
            IFeature feat = (IFeature)doc.FirstFeature();
            while (feat != null)
            {
                string tName = feat.GetTypeName2();
                if (string.Equals(tName, "MeshFeatureContainer", StringComparison.OrdinalIgnoreCase))
                {
                    ContainerBBoxReport rep = new ContainerBBoxReport();
                    rep.ContainerName = feat.Name;
                    rep.FeatureType = tName;
                    rep.Suppressed = feat.IsSuppressed();

                    object cBoxObj = null;
                    double[] cBox = null;
                    try
                    {
                        if (feat.GetBox(ref cBoxObj)) cBox = cBoxObj as double[];
                    }
                    catch { }

                    double uMinX = double.MaxValue, uMinY = double.MaxValue, uMinZ = double.MaxValue;
                    double uMaxX = double.MinValue, uMaxY = double.MinValue, uMaxZ = double.MinValue;

                    IFeature sub = (IFeature)feat.GetFirstSubFeature();
                    while (sub != null)
                    {
                        rep.SubBodyCount++;
                        IBody2 b = sub.GetSpecificFeature2() as IBody2;
                        bool vis = b != null && b.Visible;
                        if (vis) rep.VisibleCount++;

                        SubBodyBBoxReport sRep = new SubBodyBBoxReport();
                        sRep.Name = sub.Name;
                        sRep.Visible = vis;

                        object sBoxObj = null;
                        double[] sBox = null;
                        try
                        {
                            if (sub.GetBox(ref sBoxObj)) sBox = sBoxObj as double[];
                        }
                        catch { }

                        if (sBox != null && sBox.Length == 6)
                        {
                            sRep.MinIn = new double[] { sBox[0] / MetersPerInch, sBox[1] / MetersPerInch, sBox[2] / MetersPerInch };
                            sRep.MaxIn = new double[] { sBox[3] / MetersPerInch, sBox[4] / MetersPerInch, sBox[5] / MetersPerInch };
                            sRep.SpanIn = new double[] { sRep.MaxIn[0] - sRep.MinIn[0], sRep.MaxIn[1] - sRep.MinIn[1], sRep.MaxIn[2] - sRep.MinIn[2] };

                            if (sRep.MinIn[0] < uMinX) uMinX = sRep.MinIn[0]; if (sRep.MaxIn[0] > uMaxX) uMaxX = sRep.MaxIn[0];
                            if (sRep.MinIn[1] < uMinY) uMinY = sRep.MinIn[1]; if (sRep.MaxIn[1] > uMaxY) uMaxY = sRep.MaxIn[1];
                            if (sRep.MinIn[2] < uMinZ) uMinZ = sRep.MinIn[2]; if (sRep.MaxIn[2] > uMaxZ) uMaxZ = sRep.MaxIn[2];
                        }

                        rep.SubBodies.Add(sRep);
                        sub = (IFeature)sub.GetNextSubFeature();
                    }

                    if (cBox != null && cBox.Length == 6)
                    {
                        rep.MinIn = new double[] { cBox[0] / MetersPerInch, cBox[1] / MetersPerInch, cBox[2] / MetersPerInch };
                        rep.MaxIn = new double[] { cBox[3] / MetersPerInch, cBox[4] / MetersPerInch, cBox[5] / MetersPerInch };
                        rep.SpanIn = new double[] { rep.MaxIn[0] - rep.MinIn[0], rep.MaxIn[1] - rep.MinIn[1], rep.MaxIn[2] - rep.MinIn[2] };
                    }
                    else if (uMinX < double.MaxValue)
                    {
                        rep.MinIn = new double[] { uMinX, uMinY, uMinZ };
                        rep.MaxIn = new double[] { uMaxX, uMaxY, uMaxZ };
                        rep.SpanIn = new double[] { uMaxX - uMinX, uMaxY - uMinY, uMaxZ - uMinZ };
                    }

                    list.Add(rep);
                }
                feat = (IFeature)feat.GetNextFeature();
            }
            return list;
        }

        public static void CreateOrUpdateBoundingBoxSketch(IModelDoc2 doc, List<ContainerBBoxReport> reports)
        {
            const string sketchName = "Graphics_BoundingBoxes_Ref";
            IPartDoc part = (IPartDoc)doc;
            IFeature old = (IFeature)part.FeatureByName(sketchName);
            if (old != null)
            {
                doc.ClearSelection2(true);
                old.Select2(false, 0);
                doc.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed);
                doc.EditRebuild3();
            }

            ISketchManager sm = doc.SketchManager;
            sm.Insert3DSketch(true);
            sm.AddToDB = true;
            foreach (ContainerBBoxReport rep in reports)
            {
                if (rep.Suppressed || rep.VisibleCount == 0 || rep.MinIn == null || rep.MaxIn == null) continue;
                double x0 = rep.MinIn[0] * MetersPerInch, y0 = rep.MinIn[1] * MetersPerInch, z0 = rep.MinIn[2] * MetersPerInch;
                double x1 = rep.MaxIn[0] * MetersPerInch, y1 = rep.MaxIn[1] * MetersPerInch, z1 = rep.MaxIn[2] * MetersPerInch;
                DrawConstructionEdge(sm, x0, y0, z0, x1, y0, z0);
                DrawConstructionEdge(sm, x1, y0, z0, x1, y1, z0);
                DrawConstructionEdge(sm, x1, y1, z0, x0, y1, z0);
                DrawConstructionEdge(sm, x0, y1, z0, x0, y0, z0);
                DrawConstructionEdge(sm, x0, y0, z1, x1, y0, z1);
                DrawConstructionEdge(sm, x1, y0, z1, x1, y1, z1);
                DrawConstructionEdge(sm, x1, y1, z1, x0, y1, z1);
                DrawConstructionEdge(sm, x0, y1, z1, x0, y0, z1);
                DrawConstructionEdge(sm, x0, y0, z0, x0, y0, z1);
                DrawConstructionEdge(sm, x1, y0, z0, x1, y0, z1);
                DrawConstructionEdge(sm, x1, y1, z0, x1, y1, z1);
                DrawConstructionEdge(sm, x0, y1, z0, x0, y1, z1);
            }
            sm.AddToDB = false;
            ISketch sk = sm.ActiveSketch;
            sm.Insert3DSketch(true);
            if (sk != null)
            {
                IFeature skFeat = (IFeature)sk;
                skFeat.Name = sketchName;
            }
        }

        private static void DrawConstructionEdge(ISketchManager sm, double x0, double y0, double z0, double x1, double y1, double z1)
        {
            ISketchSegment seg = (ISketchSegment)sm.CreateLine(x0, y0, z0, x1, y1, z1);
            if (seg != null) seg.ConstructionGeometry = true;
        }
    }

    public class PanelStripSpec
    {
        public int Index;
        public string SourceFile;
        public string VertImagePath;
        public string HorizImagePath;
        public double WidthIn;
        public double HeightIn;
        public int CropWidthPx;
        public int CropHeightPx;
        public double MeanR;
        public double MeanG;
        public double MeanB;
        public double MeanLuma;
        public double ColLumaSpread;
        public double DarkFraction;
        public double SapwoodFraction;
    }

    public static class BubingaPanelChopper
    {
        public static List<PanelStripSpec> EnsureChoppedPanels(Dictionary<string, object> texCfg, string exportDir)
        {
            List<PanelStripSpec> panels = new List<PanelStripSpec>();
            if (texCfg == null) return panels;

            string outDir = GetStringLocal(texCfg, "panel_output_dir", "");
            if (string.IsNullOrEmpty(outDir))
            {
                outDir = Path.Combine(exportDir, "bubinga_panels");
            }
            outDir = System.Environment.ExpandEnvironmentVariables(outDir);
            if (!Directory.Exists(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            double defaultMinWidthIn = GetDoubleLocal(texCfg, "panel_min_width_in", 4.0);
            double defaultMaxWidthIn = GetDoubleLocal(texCfg, "panel_max_width_in", 6.0);
            List<object> sheets = GetListLocal(texCfg, "panel_sheets");
            ImageCodecInfo jpegCodec = FindJpegCodec();

            int panelIdx = 0;
            foreach (object sheetObj in sheets)
            {
                Dictionary<string, object> sheet = sheetObj as Dictionary<string, object>;
                if (sheet == null) continue;

                string fileName = GetStringLocal(sheet, "file_name", "");
                if (string.IsNullOrEmpty(fileName)) continue;
                string srcPath = Path.IsPathRooted(fileName) ? fileName : Path.Combine(exportDir, fileName);
                if (!File.Exists(srcPath))
                {
                    throw new FileNotFoundException("Bubinga panel texture sheet not found: " + srcPath);
                }

                DateTime srcWriteUtc = File.GetLastWriteTimeUtc(srcPath);
                double dpi = GetDoubleLocal(sheet, "dpi_px_per_in", 0.0);
                double sheetMinW = GetDoubleLocal(sheet, "min_width_in", defaultMinWidthIn);
                double sheetMaxW = GetDoubleLocal(sheet, "max_width_in", defaultMaxWidthIn);

                using (Bitmap srcBmp = new Bitmap(srcPath))
                {
                    int imgW = srcBmp.Width;
                    int imgH = srcBmp.Height;
                    if (dpi <= 0.0)
                    {
                        dpi = (imgW >= 3600) ? 152.0 : 68.0;
                    }

                    int y0 = 0;
                    int y1 = imgH - 1;
                    List<object> yRange = GetListLocal(sheet, "y_range");
                    if (yRange.Count >= 2)
                    {
                        y0 = Math.Max(0, Math.Min(imgH - 2, Convert.ToInt32(yRange[0], CultureInfo.InvariantCulture)));
                        y1 = Math.Max(y0 + 1, Math.Min(imgH - 1, Convert.ToInt32(yRange[1], CultureInfo.InvariantCulture)));
                    }
                    int cropH = y1 - y0 + 1;

                    List<int[]> xRanges = new List<int[]>();
                    List<object> cfgXRanges = GetListLocal(sheet, "x_ranges");
                    if (cfgXRanges.Count > 0)
                    {
                        foreach (object xrObj in cfgXRanges)
                        {
                            List<object> pair = AsList(xrObj);
                            if (pair.Count >= 2)
                            {
                                int x0 = Math.Max(0, Math.Min(imgW - 2, Convert.ToInt32(pair[0], CultureInfo.InvariantCulture)));
                                int x1 = Math.Max(x0 + 1, Math.Min(imgW - 1, Convert.ToInt32(pair[1], CultureInfo.InvariantCulture)));
                                xRanges.Add(new int[] { x0, x1 });
                            }
                        }
                    }
                    else
                    {
                        xRanges = DetectPanelRangesAuto(srcBmp);
                    }

                    foreach (int[] xr in xRanges)
                    {
                        panelIdx++;
                        int x0 = xr[0];
                        int x1 = xr[1];
                        int cropW = x1 - x0 + 1;

                        double rawWidthIn = (double)cropW / dpi;
                        double widthIn = Math.Max(sheetMinW, Math.Min(sheetMaxW, rawWidthIn));
                        double heightIn = widthIn * ((double)cropH / (double)cropW);

                        string tag = "panel_" + panelIdx.ToString("D2", CultureInfo.InvariantCulture);
                        string vertPath = Path.Combine(outDir, tag + "_vert.jpg");
                        string horizPath = Path.Combine(outDir, tag + "_horiz.jpg");

                        bool needWrite = true;
                        if (File.Exists(vertPath) && File.Exists(horizPath))
                        {
                            DateTime vWrite = File.GetLastWriteTimeUtc(vertPath);
                            DateTime hWrite = File.GetLastWriteTimeUtc(horizPath);
                            if (vWrite >= srcWriteUtc && hWrite >= srcWriteUtc)
                            {
                                needWrite = false;
                            }
                        }

                        if (needWrite)
                        {
                            Rectangle cropRect = new Rectangle(x0, y0, cropW, cropH);
                            using (Bitmap vertBmp = srcBmp.Clone(cropRect, srcBmp.PixelFormat))
                            {
                                SaveJpegHighQuality(vertBmp, vertPath, jpegCodec, 95L);
                                using (Bitmap horizBmp = (Bitmap)vertBmp.Clone())
                                {
                                    horizBmp.RotateFlip(RotateFlipType.Rotate90FlipNone);
                                    SaveJpegHighQuality(horizBmp, horizPath, jpegCodec, 95L);
                                }
                            }
                        }

                        PanelStripSpec spec = new PanelStripSpec();
                        spec.Index = panelIdx;
                        spec.SourceFile = fileName;
                        spec.VertImagePath = vertPath;
                        spec.HorizImagePath = horizPath;
                        spec.WidthIn = widthIn;
                        spec.HeightIn = heightIn;
                        spec.CropWidthPx = cropW;
                        spec.CropHeightPx = cropH;
                        MeasurePanelTone(vertPath, spec);
                        panels.Add(spec);
                    }
                }
            }
            return panels;
        }

        public static string ComposeGlueUpImage(
            List<PanelStripSpec> allPanels,
            Dictionary<string, object> texCfg,
            string exportDir,
            string slug,
            int panelCount,
            double targetLengthIn,
            double targetWidthIn,
            bool verticalGrainImage,
            Random rng,
            out double outWidthIn,
            out double outHeightIn)
        {
            string outDir = GetStringLocal(texCfg, "panel_output_dir", "");
            if (string.IsNullOrEmpty(outDir)) outDir = Path.Combine(exportDir, "bubinga_panels");
            outDir = System.Environment.ExpandEnvironmentVariables(outDir);
            if (!Directory.Exists(outDir)) Directory.CreateDirectory(outDir);

            // Prefer full-width boards (>= 3.95") that cover the target length
            List<PanelStripSpec> fullWidth = new List<PanelStripSpec>();
            foreach (PanelStripSpec p in allPanels)
            {
                if (p.WidthIn >= 3.95) fullWidth.Add(p);
            }
            if (fullWidth.Count == 0) fullWidth.AddRange(allPanels);

            List<PanelStripSpec> pool = new List<PanelStripSpec>();
            foreach (PanelStripSpec p in fullWidth)
            {
                if (p.HeightIn >= targetLengthIn * 0.99) pool.Add(p);
            }
            if (pool.Count < panelCount)
            {
                pool.Clear();
                pool.AddRange(fullWidth);
                pool.Sort(delegate(PanelStripSpec a, PanelStripSpec b)
                {
                    return b.HeightIn.CompareTo(a.HeightIn);
                });
                if (pool.Count > Math.Max(panelCount, 8))
                {
                    pool.RemoveRange(Math.Max(panelCount, 8), pool.Count - Math.Max(panelCount, 8));
                }
            }

            // Select tone-matched heartwood boards so paler and darker boards are never mixed together
            double minLuma = GetDoubleLocal(texCfg, "glue_up_luma_min", 56.0);
            double maxLuma = GetDoubleLocal(texCfg, "glue_up_luma_max", 96.0);
            double maxColSpread = GetDoubleLocal(texCfg, "max_glue_up_col_spread", 35.0);
            double maxLumaSpread = GetDoubleLocal(texCfg, "max_glue_up_luma_spread", 15.0);
            double maxToneDist = GetDoubleLocal(texCfg, "max_glue_up_tone_distance", 24.0);
            double harmonize = GetDoubleLocal(texCfg, "glue_up_tone_harmonize", 0.40);
            List<PanelStripSpec> chosen = SelectToneMatchedBoards(pool, panelCount, minLuma, maxLuma, maxColSpread, maxLumaSpread, maxToneDist, rng);

            double grpR = 0.0, grpG = 0.0, grpB = 0.0;
            foreach (PanelStripSpec p in chosen)
            {
                grpR += p.MeanR; grpG += p.MeanG; grpB += p.MeanB;
            }
            grpR /= Math.Max(1, chosen.Count);
            grpG /= Math.Max(1, chosen.Count);
            grpB /= Math.Max(1, chosen.Count);

            double maxBoardLenIn = 0.0;
            foreach (PanelStripSpec p in chosen)
            {
                if (p.HeightIn > maxBoardLenIn) maxBoardLenIn = p.HeightIn;
            }
            double compLenIn = Math.Max(targetLengthIn, maxBoardLenIn);
            double compWidIn = Math.Max(1.0, targetWidthIn);

            int maxPx = 3600;
            double pxPerIn = Math.Min(90.0, (double)maxPx / Math.Max(compLenIn, compWidIn));
            int canvasH = Math.Max(256, (int)Math.Round(compLenIn * pxPerIn));
            int canvasW = Math.Max(128, (int)Math.Round(compWidIn * pxPerIn));

            // Clean up any previous glueup_<slug>*.jpg and write with a unique stamp to bust SOLIDWORKS's path-keyed texture cache
            try
            {
                string legacyOut = Path.Combine(outDir, "glueup_" + slug + ".jpg");
                if (File.Exists(legacyOut)) File.Delete(legacyOut);
                foreach (string oldFile in Directory.GetFiles(outDir, "glueup_" + slug + "_*.jpg"))
                {
                    try { File.Delete(oldFile); } catch { }
                }
            }
            catch { }
            string stamp = Guid.NewGuid().ToString("N").Substring(0, 8);
            string outPath = Path.Combine(outDir, "glueup_" + slug + "_" + stamp + ".jpg");
            ImageCodecInfo jpegCodec = FindJpegCodec();

            using (Bitmap canvas = new Bitmap(canvasW, canvasH, PixelFormat.Format24bppRgb))
            using (Graphics g = Graphics.FromImage(canvas))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;

                int xCursor = 0;
                for (int k = 0; k < chosen.Count; k++)
                {
                    PanelStripSpec ps = chosen[k];
                    int colW = (k == chosen.Count - 1) ? (canvasW - xCursor) : (int)Math.Round((double)canvasW / (double)chosen.Count);
                    if (colW < 1) colW = 1;

                    using (ImageAttributes ia = BuildHarmonizeAttributes(ps, grpR, grpG, grpB, harmonize))
                    using (Bitmap stave = new Bitmap(ps.VertImagePath))
                    {
                        int sw = stave.Width;
                        int sh = stave.Height;
                        if (ps.HeightIn >= compLenIn * 0.80)
                        {
                            // Continuous slice from the stave with zero artificial horizontal butt-joint seam
                            int needSrcH = Math.Max(16, Math.Min(sh, (int)Math.Round((double)sh * Math.Min(1.0, compLenIn / ps.HeightIn))));
                            int maxShift = Math.Max(0, sh - needSrcH);
                            int yStart = maxShift > 0 ? rng.Next(maxShift + 1) : 0;
                            g.DrawImage(stave,
                                new Rectangle(xCursor, 0, colW, canvasH),
                                0, yStart, sw, needSrcH,
                                GraphicsUnit.Pixel, ia);
                        }
                        else
                        {
                            int yShift = rng.Next(sh);
                            int firstSrcH = sh - yShift;
                            int dstH1 = (int)Math.Round((double)canvasH * ((double)firstSrcH / (double)sh));
                            if (dstH1 > 0)
                            {
                                g.DrawImage(stave,
                                    new Rectangle(xCursor, 0, colW, dstH1),
                                    0, yShift, sw, firstSrcH,
                                    GraphicsUnit.Pixel, ia);
                            }
                            if (dstH1 < canvasH && yShift > 0)
                            {
                                g.DrawImage(stave,
                                    new Rectangle(xCursor, dstH1, colW, canvasH - dstH1),
                                    0, 0, sw, yShift,
                                    GraphicsUnit.Pixel, ia);
                            }
                        }
                    }

                    if (k > 0)
                    {
                        using (Pen seamPen = new Pen(Color.FromArgb(140, 38, 20, 10), 1.5f))
                        {
                            g.DrawLine(seamPen, xCursor, 0, xCursor, canvasH - 1);
                        }
                    }
                    xCursor += colW;
                }

                if (verticalGrainImage)
                {
                    SaveJpegHighQuality(canvas, outPath, jpegCodec, 95L);
                    outWidthIn = compWidIn;
                    outHeightIn = compLenIn;
                }
                else
                {
                    canvas.RotateFlip(RotateFlipType.Rotate90FlipNone);
                    SaveJpegHighQuality(canvas, outPath, jpegCodec, 95L);
                    outWidthIn = compLenIn;
                    outHeightIn = compWidIn;
                }
            }

            return outPath;
        }

        private static void MeasurePanelTone(string imagePath, PanelStripSpec spec)
        {
            using (Bitmap bmp = new Bitmap(imagePath))
            {
                int w = bmp.Width;
                int h = bmp.Height;
                int cols = 24;
                int rows = 48;
                double sumR = 0.0, sumG = 0.0, sumB = 0.0;
                double[] colLuma = new double[cols];
                int total = 0;
                int darkCnt = 0;
                int sapCnt = 0;
                for (int c = 0; c < cols; c++)
                {
                    int x = Math.Max(0, Math.Min(w - 1, (int)((c + 0.5) * w / cols)));
                    double cSum = 0.0;
                    for (int r = 0; r < rows; r++)
                    {
                        int y = Math.Max(0, Math.Min(h - 1, (int)((r + 0.5) * h / rows)));
                        Color px = bmp.GetPixel(x, y);
                        sumR += px.R; sumG += px.G; sumB += px.B;
                        double luma = 0.299 * px.R + 0.587 * px.G + 0.114 * px.B;
                        cSum += luma;
                        if (luma < 38.0) darkCnt++;
                        if (luma > 125.0) sapCnt++;
                        total++;
                    }
                    colLuma[c] = cSum / rows;
                }
                spec.MeanR = sumR / Math.Max(1, total);
                spec.MeanG = sumG / Math.Max(1, total);
                spec.MeanB = sumB / Math.Max(1, total);
                spec.MeanLuma = 0.299 * spec.MeanR + 0.587 * spec.MeanG + 0.114 * spec.MeanB;
                spec.DarkFraction = (double)darkCnt / Math.Max(1, total);
                spec.SapwoodFraction = (double)sapCnt / Math.Max(1, total);
                Array.Sort(colLuma);
                int loIdx = Math.Max(0, (int)(cols * 0.1));
                int hiIdx = Math.Min(cols - 1, (int)(cols * 0.9));
                spec.ColLumaSpread = colLuma[hiIdx] - colLuma[loIdx];
            }
        }

        private static double ComputeToneDistance(PanelStripSpec a, PanelStripSpec b)
        {
            double dl = a.MeanLuma - b.MeanLuma;
            double dr = a.MeanR - b.MeanR;
            double dg = a.MeanG - b.MeanG;
            double db = a.MeanB - b.MeanB;
            return Math.Sqrt(2.0 * dl * dl + 0.5 * (dr * dr + dg * dg + db * db));
        }

        private static List<PanelStripSpec> SelectToneMatchedBoards(
            List<PanelStripSpec> pool,
            int panelCount,
            double minLuma,
            double maxLuma,
            double maxColSpread,
            double maxLumaSpread,
            double maxToneDist,
            Random rng)
        {
            List<PanelStripSpec> heartwoodUniform = new List<PanelStripSpec>();
            foreach (PanelStripSpec p in pool)
            {
                if (p.ColLumaSpread <= maxColSpread && p.MeanLuma >= minLuma && p.MeanLuma <= maxLuma)
                {
                    heartwoodUniform.Add(p);
                }
            }
            List<PanelStripSpec> uniform = new List<PanelStripSpec>();
            if (heartwoodUniform.Count >= panelCount)
            {
                uniform = heartwoodUniform;
            }
            else
            {
                foreach (PanelStripSpec p in pool)
                {
                    if (p.ColLumaSpread <= 48.0) uniform.Add(p);
                }
            }
            List<PanelStripSpec> work = (uniform.Count >= panelCount) ? uniform : new List<PanelStripSpec>(pool);
            if (work.Count <= panelCount)
            {
                List<PanelStripSpec> small = new List<PanelStripSpec>(work);
                while (small.Count < panelCount) small.Add(work[small.Count % work.Count]);
                return small;
            }

            List<List<PanelStripSpec>> validGroups = new List<List<PanelStripSpec>>();
            List<List<PanelStripSpec>> allGroups = new List<List<PanelStripSpec>>();
            List<double> allScores = new List<double>();

            for (int aIdx = 0; aIdx < work.Count; aIdx++)
            {
                PanelStripSpec anchor = work[aIdx];
                List<PanelStripSpec> others = new List<PanelStripSpec>();
                for (int j = 0; j < work.Count; j++)
                {
                    if (j != aIdx) others.Add(work[j]);
                }
                others.Sort(delegate(PanelStripSpec x, PanelStripSpec y)
                {
                    return ComputeToneDistance(anchor, x).CompareTo(ComputeToneDistance(anchor, y));
                });

                List<PanelStripSpec> grp = new List<PanelStripSpec>(panelCount);
                grp.Add(anchor);
                for (int k = 0; k < panelCount - 1; k++) grp.Add(others[k]);

                double minL = double.MaxValue, maxL = double.MinValue, maxDist = 0.0;
                for (int i = 0; i < grp.Count; i++)
                {
                    if (grp[i].MeanLuma < minL) minL = grp[i].MeanLuma;
                    if (grp[i].MeanLuma > maxL) maxL = grp[i].MeanLuma;
                    for (int j = i + 1; j < grp.Count; j++)
                    {
                        double d = ComputeToneDistance(grp[i], grp[j]);
                        if (d > maxDist) maxDist = d;
                    }
                }
                double lumaSpread = maxL - minL;
                allGroups.Add(grp);
                allScores.Add(maxDist + lumaSpread);
                if (lumaSpread <= maxLumaSpread && maxDist <= maxToneDist)
                {
                    validGroups.Add(grp);
                }
            }

            List<PanelStripSpec> picked;
            if (validGroups.Count > 0)
            {
                picked = validGroups[rng.Next(validGroups.Count)];
            }
            else
            {
                int[] order = new int[allGroups.Count];
                for (int i = 0; i < order.Length; i++) order[i] = i;
                Array.Sort(order, delegate(int x, int y) { return allScores[x].CompareTo(allScores[y]); });
                int pickTop = Math.Min(2, order.Length);
                picked = allGroups[order[rng.Next(pickTop)]];
            }

            // Shuffle board order within the tone-matched group
            List<PanelStripSpec> result = new List<PanelStripSpec>(picked);
            for (int i = result.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                PanelStripSpec tmp = result[i]; result[i] = result[j]; result[j] = tmp;
            }
            return result;
        }

        private static ImageAttributes BuildHarmonizeAttributes(
            PanelStripSpec ps,
            double grpR,
            double grpG,
            double grpB,
            double harmonize)
        {
            ImageAttributes ia = new ImageAttributes();
            if (harmonize <= 0.0 || ps.MeanR <= 1.0 || ps.MeanG <= 1.0 || ps.MeanB <= 1.0) return ia;

            float gR = ClampGain((float)(1.0 + harmonize * (grpR / ps.MeanR - 1.0)), 0.85f, 1.15f);
            float gG = ClampGain((float)(1.0 + harmonize * (grpG / ps.MeanG - 1.0)), 0.85f, 1.15f);
            float gB = ClampGain((float)(1.0 + harmonize * (grpB / ps.MeanB - 1.0)), 0.85f, 1.15f);
            ColorMatrix cm = new ColorMatrix(new float[][] {
                new float[] { gR, 0,  0,  0, 0 },
                new float[] { 0,  gG, 0,  0, 0 },
                new float[] { 0,  0,  gB, 0, 0 },
                new float[] { 0,  0,  0,  1, 0 },
                new float[] { 0,  0,  0,  0, 1 }
            });
            ia.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
            return ia;
        }

        private static float ClampGain(float val, float minVal, float maxVal)
        {
            if (val < minVal) return minVal;
            if (val > maxVal) return maxVal;
            return val;
        }

        private static List<int[]> DetectPanelRangesAuto(Bitmap bmp)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            int yStart = Math.Max(0, (int)(h * 0.1));
            int yEnd = Math.Min(h - 1, (int)(h * 0.9));
            int yStep = Math.Max(1, (yEnd - yStart) / 60);

            double[] colDiff = new double[w];
            for (int x = 1; x < w - 1; x++)
            {
                double sum = 0.0;
                int count = 0;
                for (int y = yStart; y <= yEnd; y += yStep)
                {
                    Color cL = bmp.GetPixel(x - 1, y);
                    Color cR = bmp.GetPixel(x + 1, y);
                    double d = Math.Abs(cL.R - cR.R) + Math.Abs(cL.G - cR.G) + Math.Abs(cL.B - cR.B);
                    sum += d;
                    count++;
                }
                colDiff[x] = count > 0 ? (sum / count) : 0.0;
            }

            double avg = 0.0;
            for (int x = 1; x < w - 1; x++) avg += colDiff[x];
            avg /= Math.Max(1, w - 2);
            double thresh = avg * 2.5;

            int minPanelPx = Math.Max(50, w / 16);
            int pad = Math.Max(4, w / 600);
            List<int> seams = new List<int>();
            int lastSeam = 0;
            for (int x = minPanelPx; x < w - minPanelPx; x++)
            {
                if (colDiff[x] > thresh && colDiff[x] >= colDiff[x - 1] && colDiff[x] >= colDiff[x + 1])
                {
                    if (x - lastSeam >= minPanelPx)
                    {
                        seams.Add(x);
                        lastSeam = x;
                    }
                }
            }

            List<int[]> ranges = new List<int[]>();
            int curStart = pad;
            foreach (int sx in seams)
            {
                if (sx - pad > curStart + 20)
                {
                    ranges.Add(new int[] { curStart, sx - pad });
                }
                curStart = sx + pad;
            }
            if (w - 1 - pad > curStart + 20)
            {
                ranges.Add(new int[] { curStart, w - 1 - pad });
            }
            return ranges;
        }

        private static ImageCodecInfo FindJpegCodec()
        {
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            foreach (ImageCodecInfo c in codecs)
            {
                if (c.FormatID == ImageFormat.Jpeg.Guid) return c;
            }
            return null;
        }

        private static void SaveJpegHighQuality(Bitmap bmp, string path, ImageCodecInfo codec, long quality)
        {
            if (codec == null)
            {
                bmp.Save(path, ImageFormat.Jpeg);
                return;
            }
            using (EncoderParameters ep = new EncoderParameters(1))
            {
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                bmp.Save(path, codec, ep);
            }
        }

        private static string GetStringLocal(Dictionary<string, object> d, string key, string defVal)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return v.ToString();
            return defVal;
        }

        private static double GetDoubleLocal(Dictionary<string, object> d, string key, double defVal)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToDouble(v, CultureInfo.InvariantCulture);
            return defVal;
        }

        private static List<object> GetListLocal(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v)) return AsList(v);
            return new List<object>();
        }

        private static List<object> AsList(object v)
        {
            if (v is object[]) return new List<object>((object[])v);
            if (v is System.Collections.ArrayList)
            {
                List<object> l = new List<object>();
                foreach (object item in (System.Collections.ArrayList)v) l.Add(item);
                return l;
            }
            return new List<object>();
        }
    }

    public static class AspireGraphicsSyncEngine
    {
        private const double MetersPerInch = 0.0254;

        private class ZonePlan
        {
            public Dictionary<string, object> Config;
            public string FileName;
            public string StlPath;
            public string ContainerName;
            public string AlignmentMode;
            public string GrainMode;
            public StlBounds RawBounds;
            public double[,] Rot3x3;
            public Func<int, double, double, double, double[]> VertexTransform;
            public double[] ExpectedMinIn;
            public double[] ExpectedMaxIn;
            public bool MirrorBackPlane;
            public double MirrorZRaw;
            public Func<double, double, double, bool, double[]> MirroredVertexTransform;
        }

        public static string RunFromJson(
            ISldWorks swApp,
            string configJson,
            string partPathOverride,
            string exportDirOverride,
            bool inspectOnly,
            bool dryRun,
            bool createRefSketch,
            bool saveAfter)
        {
            return RunFromJson(swApp, configJson, partPathOverride, exportDirOverride, inspectOnly, dryRun, createRefSketch, saveAfter, "", false, "", -1);
        }

        public static string RunFromJson(
            ISldWorks swApp,
            string configJson,
            string partPathOverride,
            string exportDirOverride,
            bool inspectOnly,
            bool dryRun,
            bool createRefSketch,
            bool saveAfter,
            string onlyZone)
        {
            return RunFromJson(swApp, configJson, partPathOverride, exportDirOverride, inspectOnly, dryRun, createRefSketch, saveAfter, onlyZone, false, "", -1);
        }

        public static string RunFromJson(
            ISldWorks swApp,
            string configJson,
            string partPathOverride,
            string exportDirOverride,
            bool inspectOnly,
            bool dryRun,
            bool createRefSketch,
            bool saveAfter,
            string onlyZone,
            bool retextureOnly,
            string textureModeOverride,
            int randomSeedOverride)
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            Dictionary<string, object> cfg = ser.Deserialize<Dictionary<string, object>>(configJson);

            string partPath = !string.IsNullOrEmpty(partPathOverride) ? partPathOverride : GetString(cfg, "part_path");
            string exportDir = !string.IsNullOrEmpty(exportDirOverride) ? exportDirOverride : GetString(cfg, "export_dir");
            string backupDir = System.Environment.ExpandEnvironmentVariables(GetString(cfg, "backup_dir", "%TEMP%\\sw-aspire-backups"));
            string tempAlignedDir = System.Environment.ExpandEnvironmentVariables(GetString(cfg, "temp_aligned_dir", "%TEMP%\\sw-aspire-aligned"));
            double tolIn = GetDouble(cfg, "tolerance_in", 0.005);

            SyncRunReport report = new SyncRunReport();
            report.PartPath = partPath;
            report.ExportDir = exportDir;
            report.DryRun = dryRun;
            report.InspectOnly = inspectOnly;
            report.RetextureOnly = retextureOnly;

            IModelDoc2 doc = EnsurePartOpenAndActive(swApp, partPath);
            IPartDoc part = (IPartDoc)doc;

            HashSet<string> onlyZoneSet = null;
            if (!string.IsNullOrEmpty(onlyZone))
            {
                onlyZoneSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string partName in onlyZone.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = partName.Trim();
                    if (trimmed.Length > 0) onlyZoneSet.Add(trimmed);
                }
            }

            if (retextureOnly && !inspectOnly && !dryRun)
            {
                Dictionary<string, Dictionary<string, object>> zoneByContainer = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                foreach (object zo in GetList(cfg, "zones"))
                {
                    Dictionary<string, object> zd = zo as Dictionary<string, object>;
                    if (zd == null) continue;
                    string cn = GetString(zd, "container_name");
                    if (!string.IsNullOrEmpty(cn)) zoneByContainer[cn] = zd;
                }

                Dictionary<string, object> texCfg = GetDict(cfg, "texture");
                Dictionary<string, object> solidCfg = GetDict(cfg, "solid_bubinga");
                string effectiveMode = ResolveTextureMode(texCfg, textureModeOverride);
                double aspectThresh = string.Equals(effectiveMode, "legacy_single", StringComparison.OrdinalIgnoreCase)
                    ? GetDouble(texCfg, "legacy_vertical_aspect_ratio_threshold", 1.3)
                    : GetDouble(texCfg, "vertical_aspect_ratio_threshold", 1.05);

                HashSet<string> targetContainers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                List<MeshTexturingTarget> meshTargets = new List<MeshTexturingTarget>();

                IFeature cf = (IFeature)doc.FirstFeature();
                while (cf != null)
                {
                    if (string.Equals(cf.GetTypeName2(), "MeshFeatureContainer", StringComparison.OrdinalIgnoreCase))
                    {
                        if (onlyZoneSet == null || onlyZoneSet.Contains(cf.Name))
                        {
                            targetContainers.Add(cf.Name);
                            Dictionary<string, object> zd = null;
                            zoneByContainer.TryGetValue(cf.Name, out zd);
                            CollectMeshTargetsForContainer(part, cf, zd, exportDir, aspectThresh, meshTargets);
                        }
                    }
                    cf = (IFeature)cf.GetNextFeature();
                }

                bool applySolid = (onlyZoneSet == null) && GetBool(solidCfg, "enabled", false);
                report.OrphanedMaterialsDeleted = DeleteBubingaAndMeshRenderMaterials(doc, onlyZoneSet == null ? null : targetContainers, applySolid ? solidCfg : null);
                ApplyAllBubingaAppearances(doc, part, texCfg, solidCfg, exportDir, meshTargets, applySolid, textureModeOverride, randomSeedOverride, report);
                doc.GraphicsRedraw2();
                report.GraphicsBodies = GraphicsBoundingBoxInspector.Inspect(doc);

                if (saveAfter)
                {
                    int saveRc = doc.SaveSilent();
                    report.Saved = (saveRc == 0 || saveRc == 1);
                }
                report.Status = "RETEXTURED";
                return ser.Serialize(report);
            }

            // Scan STL files in exportDir
            Dictionary<string, StlFileReport> stlMap = new Dictionary<string, StlFileReport>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, StlBounds> stlBoundsMap = new Dictionary<string, StlBounds>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(exportDir))
            {
                string[] stlPaths = Directory.GetFiles(exportDir, "*.stl");
                Array.Sort(stlPaths, StringComparer.OrdinalIgnoreCase);
                foreach (string sp in stlPaths)
                {
                    string fn = Path.GetFileName(sp);
                    StlBounds sb = BinaryStlProcessor.ScanStl(sp, 1.0);
                    stlBoundsMap[fn] = sb;
                    StlFileReport sfr = new StlFileReport();
                    sfr.FileName = fn;
                    sfr.FullPath = sp;
                    sfr.FileBytes = new FileInfo(sp).Length;
                    sfr.TriangleCount = sb.TriangleCount;
                    sfr.MinIn = new double[] { sb.MinX, sb.MinY, sb.MinZ };
                    sfr.MaxIn = new double[] { sb.MaxX, sb.MaxY, sb.MaxZ };
                    sfr.SpanIn = new double[] { sb.SpanX, sb.SpanY, sb.SpanZ };
                    sfr.IslandCount = sb.Islands.Count;
                    stlMap[fn] = sfr;
                    report.StlFiles.Add(sfr);
                }
            }
            else
            {
                throw new DirectoryNotFoundException("Export directory not found: " + exportDir);
            }

            HashSet<string> ignoredFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object igObj in GetList(cfg, "ignored_files"))
            {
                if (igObj != null) ignoredFiles.Add(igObj.ToString());
            }

            if (inspectOnly)
            {
                report.GraphicsBodies = GraphicsBoundingBoxInspector.Inspect(doc);
                if (createRefSketch)
                {
                    GraphicsBoundingBoxInspector.CreateOrUpdateBoundingBoxSketch(doc, report.GraphicsBodies);
                }
                List<object> cfgZones = GetList(cfg, "zones");
                HashSet<string> mappedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object zo in cfgZones)
                {
                    Dictionary<string, object> zd = (Dictionary<string, object>)zo;
                    string fn = GetString(zd, "file_name");
                    mappedNames.Add(fn);
                    if (stlMap.ContainsKey(fn)) stlMap[fn].MappedZone = GetString(zd, "container_name");
                }
                foreach (StlFileReport sfr in report.StlFiles)
                {
                    if (ignoredFiles.Contains(sfr.FileName))
                    {
                        if (string.IsNullOrEmpty(sfr.MappedZone)) sfr.MappedZone = "IGNORED";
                    }
                    else if (!mappedNames.Contains(sfr.FileName))
                    {
                        report.UnmappedFiles.Add(sfr.FileName);
                    }
                }
                report.Status = "INSPECTED";
                return ser.Serialize(report);
            }

            // Build alignment plans from live B-Rep geometry BEFORE deleting anything
            List<object> zonesObj = GetList(cfg, "zones");
            List<ZonePlan> plans = new List<ZonePlan>();
            HashSet<string> mappedStls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (object zo in zonesObj)
            {
                Dictionary<string, object> zd = (Dictionary<string, object>)zo;
                string fn = GetString(zd, "file_name");
                string cName = GetString(zd, "container_name");
                string mode = GetString(zd, "alignment_mode");
                string grain = GetString(zd, "grain_mode", "auto");
                mappedStls.Add(fn);

                if (!stlBoundsMap.ContainsKey(fn))
                {
                    ZoneSyncResult zrMissing = new ZoneSyncResult();
                    zrMissing.FileName = fn;
                    zrMissing.ContainerName = cName;
                    zrMissing.AlignmentMode = mode;
                    zrMissing.Status = "MISSING_STL";
                    zrMissing.Message = "Export STL not found in " + exportDir;
                    report.ZoneResults.Add(zrMissing);
                    report.Warnings.Add(zrMissing.Message);
                    continue;
                }

                if (onlyZoneSet != null &&
                    !onlyZoneSet.Contains(cName) &&
                    !onlyZoneSet.Contains(fn))
                {
                    continue;
                }

                stlMap[fn].MappedZone = cName;
                StlBounds raw = stlBoundsMap[fn];
                Dictionary<string, object> targets = GetDict(zd, "targets");

                ZonePlan plan = BuildZonePlan(part, fn, Path.Combine(exportDir, fn), cName, mode, grain, raw, targets, zd);
                plan.Config = zd;
                plans.Add(plan);
            }

            foreach (StlFileReport sfr in report.StlFiles)
            {
                if (ignoredFiles.Contains(sfr.FileName))
                {
                    if (string.IsNullOrEmpty(sfr.MappedZone)) sfr.MappedZone = "IGNORED";
                }
                else if (!mappedStls.Contains(sfr.FileName))
                {
                    report.UnmappedFiles.Add(sfr.FileName);
                    report.Warnings.Add("Unmapped STL in export folder (NEEDS_AGENT_REVIEW): " + sfr.FileName);
                }
            }

            if (dryRun)
            {
                foreach (ZonePlan p in plans)
                {
                    ZoneSyncResult zr = new ZoneSyncResult();
                    zr.FileName = p.FileName;
                    zr.ContainerName = p.ContainerName;
                    zr.AlignmentMode = p.AlignmentMode;
                    zr.Status = "DRY_RUN";
                    zr.TriangleCount = p.RawBounds.TriangleCount;
                    zr.ExpectedMinIn = p.ExpectedMinIn;
                    zr.ExpectedMaxIn = p.ExpectedMaxIn;
                    report.ZoneResults.Add(zr);
                }
                report.GraphicsBodies = GraphicsBoundingBoxInspector.Inspect(doc);
                report.Status = "DRY_RUN_OK";
                return ser.Serialize(report);
            }

            // Backup original .SLDPRT before mutating (only when saving to disk)
            if (saveAfter && File.Exists(partPath))
            {
                if (!Directory.Exists(backupDir)) Directory.CreateDirectory(backupDir);
                string bkName = Path.GetFileNameWithoutExtension(partPath) + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".SLDPRT";
                string bkPath = Path.Combine(backupDir, bkName);
                File.Copy(partPath, bkPath, true);
                report.BackupPath = bkPath;
            }

            // Prepare aligned temp STLs
            if (!Directory.Exists(tempAlignedDir)) Directory.CreateDirectory(tempAlignedDir);
            List<string> tempFilesToClean = new List<string>();

            // Save & enforce STL import prefs (Graphics Body, Inches, unsegmented)
            int origModelType = swApp.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swImportStlVrmlModelType);
            int origUnits = swApp.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swImportStlVrmlUnits);
            bool origSeg = swApp.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swVrmlStlImportSegmented);

            swApp.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swImportStlVrmlModelType, (int)swImportStlVrmlModelType_e.swImportStlVrmlModelType_Graphics);
            swApp.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swImportStlVrmlUnits, 3);
            swApp.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swVrmlStlImportSegmented, false);

            IFeatureManager fm = doc.FeatureManager;
            IModelView mv = (IModelView)doc.ActiveView;
            bool prevTree = fm.EnableFeatureTree;
            bool prevGfx = mv != null ? mv.EnableGraphicsUpdate : true;

            try
            {
                fm.EnableFeatureTree = false;
                if (mv != null) mv.EnableGraphicsUpdate = false;

                // 1. Identify target containers and clean up orphaned & targeted Bubinga/mesh RenderMaterials
                HashSet<string> targetContainerNames = null;
                if (!string.IsNullOrEmpty(onlyZone))
                {
                    targetContainerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (ZonePlan zp in plans) targetContainerNames.Add(zp.ContainerName);
                }

                Dictionary<string, object> texCfg = GetDict(cfg, "texture");
                Dictionary<string, object> solidCfg = GetDict(cfg, "solid_bubinga");
                bool applySolid = (onlyZoneSet == null) && GetBool(solidCfg, "enabled", false);
                report.OrphanedMaterialsDeleted = DeleteBubingaAndMeshRenderMaterials(doc, targetContainerNames, applySolid ? solidCfg : null);

                // 2. Delete existing MeshFeatureContainer features (only matching zone if onlyZone is set, else all)
                List<IFeature> oldContainers = new List<IFeature>();
                IFeature f = (IFeature)doc.FirstFeature();
                while (f != null)
                {
                    if (string.Equals(f.GetTypeName2(), "MeshFeatureContainer", StringComparison.OrdinalIgnoreCase))
                    {
                        if (targetContainerNames == null || targetContainerNames.Contains(f.Name))
                        {
                            oldContainers.Add(f);
                        }
                    }
                    f = (IFeature)f.GetNextFeature();
                }

                if (oldContainers.Count > 0)
                {
                    foreach (IFeature oc in oldContainers)
                    {
                        if (oc.IsSuppressed())
                        {
                            doc.ClearSelection2(true);
                            oc.Select2(false, 0);
                            doc.EditUnsuppress2();
                        }
                    }
                    doc.ClearSelection2(true);
                    for (int i = 0; i < oldContainers.Count; i++)
                    {
                        oldContainers[i].Select2(i > 0, 0);
                    }
                    doc.Extension.DeleteSelection2((int)(swDeleteSelectionOptions_e.swDelete_Absorbed | swDeleteSelectionOptions_e.swDelete_Children));
                    doc.EditRebuild3();
                    report.DeletedContainersCount = oldContainers.Count;
                }

                // 3. Write aligned STLs and import each one
                List<MeshTexturingTarget> meshTargets = new List<MeshTexturingTarget>();
                string effectiveMode = ResolveTextureMode(texCfg, textureModeOverride);
                double aspectThresh = string.Equals(effectiveMode, "legacy_single", StringComparison.OrdinalIgnoreCase)
                    ? GetDouble(texCfg, "legacy_vertical_aspect_ratio_threshold", 1.3)
                    : GetDouble(texCfg, "vertical_aspect_ratio_threshold", 1.05);

                foreach (ZonePlan p in plans)
                {
                    string alignedPath = Path.Combine(tempAlignedDir, "aligned_" + p.FileName);
                    tempFilesToClean.Add(alignedPath);
                    if (p.MirrorBackPlane)
                    {
                        BinaryStlProcessor.WriteMirroredBackToBackBinaryStl(p.StlPath, alignedPath, p.MirrorZRaw, p.MirroredVertexTransform);
                    }
                    else
                    {
                        double[] actualTxMin, actualTxMax;
                        BinaryStlProcessor.WriteTransformedBinaryStl(p.StlPath, alignedPath, p.RawBounds, p.Rot3x3, p.VertexTransform, out actualTxMin, out actualTxMax);
                        p.ExpectedMinIn = actualTxMin;
                        p.ExpectedMaxIn = actualTxMax;
                    }

                    HashSet<string> beforeNames = GetContainerNames(doc);
                    int impErr = 0;
                    object impObj = part.InsertImportedFeature(alignedPath, out impErr);
                    if (impObj == null || impErr != 0)
                    {
                        throw new InvalidOperationException("InsertImportedFeature failed for '" + p.FileName + "' (err=" + impErr + ").");
                    }

                    IFeature newContainer = FindNewContainer(doc, beforeNames);
                    if (newContainer == null)
                    {
                        throw new InvalidOperationException("Could not locate newly imported MeshFeatureContainer for '" + p.FileName + "'.");
                    }
                    newContainer.Name = p.ContainerName;

                    int subCount = CollectMeshTargetsForContainer(part, newContainer, p.Config, exportDir, aspectThresh, meshTargets, true);

                    object cbxo = null;
                    double[] cbx = null;
                    if (newContainer.GetBox(ref cbxo)) cbx = cbxo as double[];

                    ZoneSyncResult zr = new ZoneSyncResult();
                    zr.FileName = p.FileName;
                    zr.ContainerName = p.ContainerName;
                    zr.AlignmentMode = p.AlignmentMode;
                    zr.TriangleCount = p.RawBounds.TriangleCount;
                    zr.SubBodyCount = subCount;
                    zr.ExpectedMinIn = p.ExpectedMinIn;
                    zr.ExpectedMaxIn = p.ExpectedMaxIn;
                    if (cbx != null && cbx.Length == 6)
                    {
                        zr.ActualMinIn = new double[] { cbx[0] / MetersPerInch, cbx[1] / MetersPerInch, cbx[2] / MetersPerInch };
                        zr.ActualMaxIn = new double[] { cbx[3] / MetersPerInch, cbx[4] / MetersPerInch, cbx[5] / MetersPerInch };
                        double maxDev = 0;
                        for (int k = 0; k < 3; k++)
                        {
                            maxDev = Math.Max(maxDev, Math.Abs(zr.ActualMinIn[k] - zr.ExpectedMinIn[k]));
                            maxDev = Math.Max(maxDev, Math.Abs(zr.ActualMaxIn[k] - zr.ExpectedMaxIn[k]));
                        }
                        zr.MaxDeviationIn = maxDev;
                        zr.Status = maxDev <= tolIn ? "OK" : "TOLERANCE_WARN";
                        if (maxDev > tolIn)
                        {
                            report.Warnings.Add(p.ContainerName + " deviation " + maxDev.ToString("F4", CultureInfo.InvariantCulture) + " in > " + tolIn.ToString("F4", CultureInfo.InvariantCulture));
                        }
                    }
                    else
                    {
                        zr.Status = "NO_BBOX";
                    }
                    report.ZoneResults.Add(zr);
                }

                // 4. Apply Bubinga textures to graphics bodies and solid Bubinga components
                ApplyAllBubingaAppearances(doc, part, texCfg, solidCfg, exportDir, meshTargets, applySolid, textureModeOverride, randomSeedOverride, report);

                doc.EditRebuild3();
                report.GraphicsBodies = GraphicsBoundingBoxInspector.Inspect(doc);

                if (saveAfter)
                {
                    int saveRc = doc.SaveSilent();
                    report.Saved = (saveRc == 0 || saveRc == 1);
                }

                report.Status = report.UnmappedFiles.Count > 0 ? "SUCCESS_WITH_UNMAPPED" : "SUCCESS";
            }
            catch (Exception ex)
            {
                report.Status = "ERROR";
                report.Error = ex.ToString();
            }
            finally
            {
                fm.EnableFeatureTree = prevTree;
                if (mv != null) mv.EnableGraphicsUpdate = prevGfx;
                swApp.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swImportStlVrmlModelType, origModelType);
                swApp.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swImportStlVrmlUnits, origUnits);
                swApp.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swVrmlStlImportSegmented, origSeg);

                foreach (string tf in tempFilesToClean)
                {
                    try { if (File.Exists(tf)) File.Delete(tf); } catch { }
                }
            }

            return ser.Serialize(report);
        }

        private static ZonePlan BuildZonePlan(
            IPartDoc part,
            string fileName,
            string stlPath,
            string containerName,
            string mode,
            string grainMode,
            StlBounds raw,
            Dictionary<string, object> targets,
            Dictionary<string, object> zoneCfg)
        {
            ZonePlan p = new ZonePlan();
            p.FileName = fileName;
            p.StlPath = stlPath;
            p.ContainerName = containerName;
            p.AlignmentMode = mode;
            p.GrainMode = grainMode;
            p.RawBounds = raw;

            if (string.Equals(mode, "front_face_frame", StringComparison.OrdinalIgnoreCase))
            {
                IBody2 leftBody = FindSolidBody(part, GetString(targets, "left_body"));
                IBody2 planeBody = FindSolidBody(part, GetString(targets, "plane_body"));
                double[] leftBox = GetBodyBoxIn(leftBody);
                double[] planeBox = GetBodyBoxIn(planeBody);

                double x0 = leftBox[0];
                double y0 = leftBox[1];
                double z0 = planeBox[5];
                double dz = z0 - raw.MinZ;

                List<double[]> recessedList = new List<double[]>();
                foreach (object rObj in GetList(zoneCfg, "recessed_regions"))
                {
                    Dictionary<string, object> rDict = rObj as Dictionary<string, object>;
                    if (rDict == null) continue;
                    double[] pBox = GetBodyBoxIn(FindSolidBody(part, GetString(rDict, "panel_body")));
                    double[] lBox = GetBodyBoxIn(FindSolidBody(part, GetString(rDict, "left_clearance_body")));
                    double[] rBox = GetBodyBoxIn(FindSolidBody(part, GetString(rDict, "right_clearance_body")));
                    double[] aBox = GetBodyBoxIn(FindSolidBody(part, GetString(rDict, "above_rail_body")));
                    // { xMin, xMax, yMin, zPanel }
                    recessedList.Add(new double[] { lBox[3], rBox[0], aBox[4], pBox[5] });
                }

                p.Rot3x3 = Identity3();
                p.VertexTransform = delegate(int island, double x, double y, double z)
                {
                    double xSw = x0 + x;
                    double ySw = y0 + y;
                    double zSw = z + dz;
                    for (int ri = 0; ri < recessedList.Count; ri++)
                    {
                        double[] rr = recessedList[ri];
                        if (xSw > rr[0] && xSw < rr[1] && ySw > rr[2])
                        {
                            zSw = rr[3] + (z - raw.MinZ);
                            break;
                        }
                    }
                    return new double[] { xSw, ySw, zSw };
                };
                p.ExpectedMinIn = new double[] { x0 + raw.MinX, y0 + raw.MinY, z0 };
                p.ExpectedMaxIn = new double[] { x0 + raw.MaxX, y0 + raw.MaxY, z0 + raw.SpanZ };
                return p;
            }

            if (string.Equals(mode, "angled_corner_face", StringComparison.OrdinalIgnoreCase))
            {
                IBody2 leftStile = FindSolidBody(part, GetString(targets, "left_stile"));
                IBody2 rightStile = FindSolidBody(part, GetString(targets, "right_stile"));

                IFace2 fLeft = FindAngledFrontFace(leftStile);
                IFace2 fRight = FindAngledFrontFace(rightStile);
                double[] nArr = (double[])fLeft.Normal;
                double nLenXZ = Math.Sqrt(nArr[0] * nArr[0] + nArr[2] * nArr[2]);
                double nx = nArr[0] / nLenXZ;
                double nz = nArr[2] / nLenXZ;

                // Orthonormal right-handed basis: T (right along face), U (+Y up), N (outward normal)
                double[] T = new double[] { nz, 0.0, -nx };
                double[] U = new double[] { 0.0, 1.0, 0.0 };
                double[] N = new double[] { nx, 0.0, nz };

                double tMin = double.MaxValue, tMax = double.MinValue;
                double uMin = double.MaxValue, uMax = double.MinValue;
                double dSum = 0.0;
                int vCount = 0;

                foreach (IFace2 face in new IFace2[] { fLeft, fRight })
                {
                    object[] edges = (object[])face.GetEdges();
                    foreach (object eo in edges)
                    {
                        IEdge e = (IEdge)eo;
                        foreach (IVertex vx in new IVertex[] { (IVertex)e.GetStartVertex(), (IVertex)e.GetEndVertex() })
                        {
                            if (vx == null) continue;
                            double[] ptM = (double[])vx.GetPoint();
                            double px = ptM[0] / MetersPerInch;
                            double py = ptM[1] / MetersPerInch;
                            double pz = ptM[2] / MetersPerInch;
                            double tVal = px * T[0] + pz * T[2];
                            double uVal = py;
                            double wVal = px * N[0] + pz * N[2];
                            if (tVal < tMin) tMin = tVal; if (tVal > tMax) tMax = tVal;
                            if (uVal < uMin) uMin = uVal; if (uVal > uMax) uMax = uVal;
                            dSum += wVal;
                            vCount++;
                        }
                    }
                }
                double dPlane = dSum / Math.Max(1, vCount);

                double tShift = tMin;
                double uShift = uMin;
                double wShift = dPlane - raw.MinZ;

                p.Rot3x3 = new double[,] {
                    { T[0], U[0], N[0] },
                    { T[1], U[1], N[1] },
                    { T[2], U[2], N[2] }
                };
                p.VertexTransform = delegate(int island, double x, double y, double z)
                {
                    double t = x + tShift;
                    double u = y + uShift;
                    double w = z + wShift;
                    return new double[] {
                        t * T[0] + w * N[0],
                        u,
                        t * T[2] + w * N[2]
                    };
                };

                // Exact world AABB of transformed raw box corners
                double t0 = raw.MinX + tShift, t1 = raw.MaxX + tShift;
                double u0 = raw.MinY + uShift, u1 = raw.MaxY + uShift;
                double w0 = raw.MinZ + wShift, w1 = raw.MaxZ + wShift;
                ComputeTransformedBoxExtents(p.Rot3x3, t0, u0, w0, t1, u1, w1, out p.ExpectedMinIn, out p.ExpectedMaxIn);
                return p;
            }

            if (string.Equals(mode, "stair_edge_stile", StringComparison.OrdinalIgnoreCase))
            {
                IBody2 stile = FindSolidBody(part, GetString(targets, "stile_body"));
                IBody2 shelf = FindSolidBody(part, GetString(targets, "shelf_center_body"));
                double[] stileBox = GetBodyBoxIn(stile);
                double[] shelfBox = GetBodyBoxIn(shelf);

                double xFace = stileBox[0];
                double yBot = stileBox[1];
                double yTop = stileBox[4];
                double zMin = stileBox[2];
                double zMax = stileBox[5];
                double yShelf = 0.5 * (shelfBox[1] + shelfBox[4]);

                // Basis (-90 deg about +Y, det = +1): T=(0,0,+1), U=(0,1,0), N=(-1,0,0)
                p.Rot3x3 = new double[,] {
                    {  0.0, 0.0, -1.0 },
                    {  0.0, 1.0,  0.0 },
                    {  1.0, 0.0,  0.0 }
                };

                double tShift = 0.5 * ((zMin + zMax) - (raw.MinX + raw.MaxX));
                double wShift = -raw.MinZ; // X_sw = xFace - (z - raw.MinZ)

                if (raw.SpanY <= (yTop - yBot) + 0.05)
                {
                    double uShift = 0.5 * ((yBot + yTop) - (raw.MinY + raw.MaxY));
                    p.VertexTransform = delegate(int island, double x, double y, double z)
                    {
                        return new double[] { xFace - (z + wShift), y + uShift, x + tShift };
                    };
                    p.ExpectedMinIn = new double[] { xFace - raw.SpanZ, raw.MinY + uShift, raw.MinX + tShift };
                    p.ExpectedMaxIn = new double[] { xFace, raw.MaxY + uShift, raw.MaxX + tShift };
                }
                else
                {
                    int expectedIslands = (int)Math.Round(GetDouble(targets, "expected_islands_when_oversized", 3));
                    if (raw.Islands.Count != expectedIslands)
                    {
                        throw new InvalidOperationException("stair edge.stl exceeds stile height (" + raw.SpanY.ToString("F3", CultureInfo.InvariantCulture) + " in > " + (yTop - yBot).ToString("F3", CultureInfo.InvariantCulture) + " in) and has " + raw.Islands.Count + " islands (expected " + expectedIslands + ") — NEEDS_AGENT_REVIEW.");
                    }
                    double margin = raw.MinY;
                    double[] dy = new double[3];
                    dy[0] = (yBot + margin) - raw.Islands[0].MinY;
                    dy[1] = yShelf - raw.Islands[1].MidY;
                    dy[2] = (yTop - margin) - raw.Islands[2].MaxY;

                    p.VertexTransform = delegate(int island, double x, double y, double z)
                    {
                        int idx = island < 0 ? 0 : (island > 2 ? 2 : island);
                        return new double[] { xFace - (z + wShift), y + dy[idx], x + tShift };
                    };
                    p.ExpectedMinIn = new double[] { xFace - raw.SpanZ, yBot + margin, raw.MinX + tShift };
                    p.ExpectedMaxIn = new double[] { xFace, yTop - margin, raw.MaxX + tShift };
                }
                return p;
            }

            if (string.Equals(mode, "rear_fence_top", StringComparison.OrdinalIgnoreCase))
            {
                IBody2 baseBody = FindSolidBody(part, GetString(targets, "base_body"));
                IBody2 leftBody = FindSolidBody(part, GetString(targets, "left_flush_body"));
                IBody2 rightBody = FindSolidBody(part, GetString(targets, "right_butt_body"));

                double[] baseBox = GetBodyBoxIn(baseBody);
                double[] leftBox = GetBodyBoxIn(leftBody);
                double[] rightBox = GetBodyBoxIn(rightBody);

                double xLeft = leftBox[0];
                double xRight = rightBox[0];
                double yTop = baseBox[4];
                double zMid = 0.5 * (baseBox[2] + baseBox[5]);

                double dx = (raw.SpanX > (xRight - xLeft))
                    ? (xRight - raw.MaxX)
                    : (0.5 * ((xLeft + xRight) - (raw.MinX + raw.MaxX)));
                double dy = yTop - raw.MinY;
                bool mirrorBack = GetBool(zoneCfg, "mirror_back_plane", false) || GetBool(targets, "mirror_back_plane", false);

                p.Rot3x3 = Identity3();
                if (mirrorBack)
                {
                    double zMirror = raw.MinZ;
                    double hZ = raw.MaxZ - zMirror;
                    p.MirrorBackPlane = true;
                    p.MirrorZRaw = zMirror;
                    p.MirroredVertexTransform = delegate(double x, double y, double z, bool isMirrored)
                    {
                        double zSw = isMirrored ? (zMid - (z - zMirror)) : (zMid + (z - zMirror));
                        return new double[] { x + dx, y + dy, zSw };
                    };
                    p.ExpectedMinIn = new double[] { raw.MinX + dx, yTop, zMid - hZ };
                    p.ExpectedMaxIn = new double[] { raw.MaxX + dx, yTop + raw.SpanY, zMid + hZ };
                }
                else
                {
                    double dz = zMid - raw.MidZ;
                    p.VertexTransform = delegate(int island, double x, double y, double z)
                    {
                        return new double[] { x + dx, y + dy, z + dz };
                    };
                    p.ExpectedMinIn = new double[] { raw.MinX + dx, yTop, raw.MinZ + dz };
                    p.ExpectedMaxIn = new double[] { raw.MaxX + dx, yTop + raw.SpanY, raw.MaxZ + dz };
                }
                return p;
            }

            throw new InvalidOperationException("Unsupported alignment_mode: " + mode);
        }

        private static void ComputeTransformedBoxExtents(
            double[,] R,
            double x0, double y0, double z0,
            double x1, double y1, double z1,
            out double[] minOut,
            out double[] maxOut)
        {
            minOut = new double[] { double.MaxValue, double.MaxValue, double.MaxValue };
            maxOut = new double[] { double.MinValue, double.MinValue, double.MinValue };
            double[] xs = new double[] { x0, x1 };
            double[] ys = new double[] { y0, y1 };
            double[] zs = new double[] { z0, z1 };
            for (int ix = 0; ix < 2; ix++)
                for (int iy = 0; iy < 2; iy++)
                    for (int iz = 0; iz < 2; iz++)
                    {
                        double wx = R[0, 0] * xs[ix] + R[0, 1] * ys[iy] + R[0, 2] * zs[iz];
                        double wy = R[1, 0] * xs[ix] + R[1, 1] * ys[iy] + R[1, 2] * zs[iz];
                        double wz = R[2, 0] * xs[ix] + R[2, 1] * ys[iy] + R[2, 2] * zs[iz];
                        if (wx < minOut[0]) minOut[0] = wx; if (wx > maxOut[0]) maxOut[0] = wx;
                        if (wy < minOut[1]) minOut[1] = wy; if (wy > maxOut[1]) maxOut[1] = wy;
                        if (wz < minOut[2]) minOut[2] = wz; if (wz > maxOut[2]) maxOut[2] = wz;
                    }
        }

        private static IBody2 FindSolidBody(IPartDoc part, string name)
        {
            object[] bodies = (object[])part.GetBodies2((int)swBodyType_e.swSolidBody, false);
            if (bodies != null)
            {
                foreach (object bo in bodies)
                {
                    IBody2 b = (IBody2)bo;
                    if (string.Equals(b.Name, name, StringComparison.Ordinal)) return b;
                }
            }
            throw new InvalidOperationException("Target solid body not found: '" + name + "'");
        }

        private static double[] GetBodyBoxIn(IBody2 b)
        {
            double[] bx = (double[])b.GetBodyBox();
            double[] res = new double[6];
            for (int i = 0; i < 6; i++) res[i] = bx[i] / MetersPerInch;
            return res;
        }

        private static IFace2 FindAngledFrontFace(IBody2 b)
        {
            object[] faces = (object[])b.GetFaces();
            IFace2 best = null;
            double bestArea = -1.0;
            foreach (object fo in faces)
            {
                IFace2 f = (IFace2)fo;
                ISurface s = (ISurface)f.GetSurface();
                if (!s.IsPlane()) continue;
                double[] n = (double[])f.Normal;
                if (n[0] < -0.5 && n[2] > 0.5)
                {
                    double a = f.GetArea();
                    if (a > bestArea) { bestArea = a; best = f; }
                }
            }
            if (best == null) throw new InvalidOperationException("No outward angled front face found on '" + b.Name + "'.");
            return best;
        }

        private class MeshTexturingTarget
        {
            public IFeature Feature;
            public bool IsVerticalImage;
            public double RotationRad;
            public double LengthAlongGrainIn;
            public double WidthCrossGrainIn;
        }

        private class PcaResult2D
        {
            public double AngleRad;
            public double OrientedLengthIn;
            public double OrientedWidthIn;
        }

        private static string ResolveTextureMode(Dictionary<string, object> texCfg, string textureModeOverride)
        {
            if (!string.IsNullOrEmpty(textureModeOverride))
            {
                return textureModeOverride.Trim();
            }
            string cfgMode = GetString(texCfg, "mode", "panel_strips");
            return string.IsNullOrEmpty(cfgMode) ? "panel_strips" : cfgMode;
        }

        private static int CollectMeshTargetsForContainer(
            IPartDoc part,
            IFeature container,
            Dictionary<string, object> zoneCfg,
            string exportDir,
            double aspectThresh,
            List<MeshTexturingTarget> outTargets)
        {
            return CollectMeshTargetsForContainer(part, container, zoneCfg, exportDir, aspectThresh, outTargets, false);
        }

        private static int CollectMeshTargetsForContainer(
            IPartDoc part,
            IFeature container,
            Dictionary<string, object> zoneCfg,
            string exportDir,
            double aspectThresh,
            List<MeshTexturingTarget> outTargets,
            bool ensureVisible)
        {
            string gMode = zoneCfg != null ? GetString(zoneCfg, "grain_mode", "auto") : "auto";
            string aMode = zoneCfg != null ? GetString(zoneCfg, "alignment_mode", "front_face_frame") : "front_face_frame";

            List<IFeature> subs = new List<IFeature>();
            IFeature sub = (IFeature)container.GetFirstSubFeature();
            while (sub != null)
            {
                if (ensureVisible)
                {
                    IBody2 sb = sub.GetSpecificFeature2() as IBody2;
                    if (sb != null && !sb.Visible) sb.HideBody(false);
                }
                subs.Add(sub);
                sub = (IFeature)sub.GetNextSubFeature();
            }

            Dictionary<string, PcaResult2D> pcaBySub = null;
            if (string.Equals(gMode, "primary_axis", StringComparison.OrdinalIgnoreCase) && zoneCfg != null)
            {
                string stlName = GetString(zoneCfg, "file_name", "");
                string stlPath = string.IsNullOrEmpty(stlName) ? "" : Path.Combine(exportDir, stlName);
                if (!string.IsNullOrEmpty(stlPath) && File.Exists(stlPath))
                {
                    Dictionary<string, object> targets = GetDict(zoneCfg, "targets");
                    double[] leftBox = GetBodyBoxIn(FindSolidBody(part, GetString(targets, "left_body")));
                    pcaBySub = ComputeMeshZonePrimaryAxesXY(stlPath, leftBox[0], leftBox[1], subs);
                }
            }

            foreach (IFeature s in subs)
            {
                MeshTexturingTarget mt = new MeshTexturingTarget();
                mt.Feature = s;

                object sbxo = null;
                double[] sbx = null;
                if (s.GetBox(ref sbxo)) sbx = sbxo as double[];
                double sx = (sbx != null && sbx.Length == 6) ? (sbx[3] - sbx[0]) / MetersPerInch : 4.0;
                double sy = (sbx != null && sbx.Length == 6) ? (sbx[4] - sbx[1]) / MetersPerInch : 4.0;
                double sz = (sbx != null && sbx.Length == 6) ? (sbx[5] - sbx[2]) / MetersPerInch : 0.5;

                PcaResult2D pca;
                if (pcaBySub != null && pcaBySub.TryGetValue(s.Name, out pca))
                {
                    // Horizontal image (+U grain) rotated by pca.AngleRad aligns grain along the primary axis!
                    mt.IsVerticalImage = false;
                    mt.RotationRad = pca.AngleRad;
                    mt.LengthAlongGrainIn = pca.OrientedLengthIn;
                    mt.WidthCrossGrainIn = pca.OrientedWidthIn;
                }
                else
                {
                    bool useVertical = ClassifySubBodyVertical(gMode, aMode, s, aspectThresh);
                    mt.IsVerticalImage = useVertical;
                    mt.RotationRad = 0.0;
                    double spanHoriz = string.Equals(aMode, "angled_corner_face", StringComparison.OrdinalIgnoreCase)
                        ? Math.Sqrt(sx * sx + sz * sz)
                        : (string.Equals(aMode, "stair_edge_stile", StringComparison.OrdinalIgnoreCase) ? sz : sx);
                    mt.LengthAlongGrainIn = useVertical ? sy : spanHoriz;
                    mt.WidthCrossGrainIn = useVertical ? spanHoriz : sy;
                }

                outTargets.Add(mt);
            }
            return subs.Count;
        }

        private static Dictionary<string, PcaResult2D> ComputeMeshZonePrimaryAxesXY(
            string stlPath,
            double xOffsetIn,
            double yOffsetIn,
            List<IFeature> subs)
        {
            Dictionary<string, PcaResult2D> result = new Dictionary<string, PcaResult2D>(StringComparer.OrdinalIgnoreCase);
            int n = subs.Count;
            if (n == 0) return result;

            double[][] boxes = new double[n][];
            for (int i = 0; i < n; i++)
            {
                object bxo = null;
                double[] bx = null;
                if (subs[i].GetBox(ref bxo)) bx = bxo as double[];
                if (bx != null && bx.Length == 6)
                {
                    boxes[i] = new double[] {
                        bx[0] / MetersPerInch, bx[1] / MetersPerInch,
                        bx[3] / MetersPerInch, bx[4] / MetersPerInch
                    };
                }
                else
                {
                    boxes[i] = new double[] { 0, 0, 0, 0 };
                }
            }

            double[] cnt = new double[n];
            double[] sx = new double[n];
            double[] sy = new double[n];
            double[] sxx = new double[n];
            double[] sxy = new double[n];
            double[] syy = new double[n];

            byte[] buf = new byte[50 * 4096];
            List<double>[] ptsX = new List<double>[n];
            List<double>[] ptsY = new List<double>[n];
            for (int i = 0; i < n; i++) { ptsX[i] = new List<double>(); ptsY[i] = new List<double>(); }

            using (FileStream fs = new FileStream(stlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
            using (BinaryReader br = new BinaryReader(fs))
            {
                if (fs.Length < 84) return result;
                br.ReadBytes(80);
                uint triCount = br.ReadUInt32();
                int step = Math.Max(1, (int)(triCount / 50000u));
                uint tGlobal = 0;
                uint rem = triCount;
                while (rem > 0)
                {
                    int batch = (int)Math.Min(rem, 4096u);
                    int need = batch * 50;
                    int got = 0;
                    while (got < need)
                    {
                        int r = fs.Read(buf, got, need - got);
                        if (r <= 0) break;
                        got += r;
                    }
                    for (int t = 0; t < batch; t++, tGlobal++)
                    {
                        if ((tGlobal % (uint)step) != 0) continue;
                        int off = t * 50 + 12;
                        double gx = (BitConverter.ToSingle(buf, off) + BitConverter.ToSingle(buf, off + 12) + BitConverter.ToSingle(buf, off + 24)) / 3.0 + xOffsetIn;
                        double gy = (BitConverter.ToSingle(buf, off + 4) + BitConverter.ToSingle(buf, off + 16) + BitConverter.ToSingle(buf, off + 28)) / 3.0 + yOffsetIn;

                        int bestI = -1;
                        double bestArea = double.MaxValue;
                        for (int i = 0; i < n; i++)
                        {
                            double[] b = boxes[i];
                            if (gx >= b[0] - 0.03 && gx <= b[2] + 0.03 && gy >= b[1] - 0.03 && gy <= b[3] + 0.03)
                            {
                                double area = (b[2] - b[0]) * (b[3] - b[1]);
                                if (area < bestArea) { bestArea = area; bestI = i; }
                            }
                        }
                        if (bestI >= 0)
                        {
                            cnt[bestI]++;
                            sx[bestI] += gx; sy[bestI] += gy;
                            sxx[bestI] += gx * gx; sxy[bestI] += gx * gy; syy[bestI] += gy * gy;
                            ptsX[bestI].Add(gx); ptsY[bestI].Add(gy);
                        }
                    }
                    rem -= (uint)batch;
                }
            }

            for (int i = 0; i < n; i++)
            {
                if (cnt[i] < 3) continue;
                double mx = sx[i] / cnt[i];
                double my = sy[i] / cnt[i];
                double cxx = sxx[i] / cnt[i] - mx * mx;
                double cxy = sxy[i] / cnt[i] - mx * my;
                double cyy = syy[i] / cnt[i] - my * my;
                double angleRad = 0.5 * Math.Atan2(2.0 * cxy, cxx - cyy);
                double ux = Math.Cos(angleRad), uy = Math.Sin(angleRad);
                double uMin = double.MaxValue, uMax = double.MinValue;
                double vMin = double.MaxValue, vMax = double.MinValue;
                for (int k = 0; k < ptsX[i].Count; k++)
                {
                    double dx = ptsX[i][k] - mx;
                    double dy = ptsY[i][k] - my;
                    double u = dx * ux + dy * uy;
                    double v = -dx * uy + dy * ux;
                    if (u < uMin) uMin = u; if (u > uMax) uMax = u;
                    if (v < vMin) vMin = v; if (v > vMax) vMax = v;
                }
                PcaResult2D pca = new PcaResult2D();
                pca.AngleRad = angleRad;
                pca.OrientedLengthIn = Math.Max(0.5, uMax - uMin);
                pca.OrientedWidthIn = Math.Max(0.5, vMax - vMin);
                result[subs[i].Name] = pca;
            }
            return result;
        }

        private static PcaResult2D ComputeSolidBodyPrimaryAxisXY(IBody2 body)
        {
            object[] faces = (object[])body.GetFaces();
            double sumW = 0, mx = 0, my = 0;
            List<double[]> pts = new List<double[]>();
            if (faces != null)
            {
                foreach (object fo in faces)
                {
                    IFace2 fc = (IFace2)fo;
                    float[] tris = fc.GetTessTriangles(true) as float[];
                    if (tris == null) continue;
                    for (int i = 0; i + 8 < tris.Length; i += 9)
                    {
                        double x0 = tris[i] / MetersPerInch, y0 = tris[i + 1] / MetersPerInch, z0 = tris[i + 2] / MetersPerInch;
                        double x1 = tris[i + 3] / MetersPerInch, y1 = tris[i + 4] / MetersPerInch, z1 = tris[i + 5] / MetersPerInch;
                        double x2 = tris[i + 6] / MetersPerInch, y2 = tris[i + 7] / MetersPerInch, z2 = tris[i + 8] / MetersPerInch;
                        double ux = x1 - x0, uy = y1 - y0, uz = z1 - z0;
                        double vx = x2 - x0, vy = y2 - y0, vz = z2 - z0;
                        double cx = uy * vz - uz * vy, cy = uz * vx - ux * vz, cz = ux * vy - uy * vx;
                        double area = 0.5 * Math.Sqrt(cx * cx + cy * cy + cz * cz);
                        if (area <= 1e-9) continue;
                        double gx = (x0 + x1 + x2) / 3.0;
                        double gy = (y0 + y1 + y2) / 3.0;
                        pts.Add(new double[] { gx, gy, area });
                        sumW += area; mx += area * gx; my += area * gy;
                    }
                }
            }
            PcaResult2D res = new PcaResult2D();
            if (sumW <= 0.0 || pts.Count == 0)
            {
                double[] bx = GetBodyBoxIn(body);
                double sx = bx[3] - bx[0], sy = bx[4] - bx[1];
                res.AngleRad = (sy > sx) ? (Math.PI * 0.5) : 0.0;
                res.OrientedLengthIn = Math.Max(sx, sy);
                res.OrientedWidthIn = Math.Min(sx, sy);
                return res;
            }
            mx /= sumW; my /= sumW;
            double cxx = 0, cxy = 0, cyy = 0;
            foreach (double[] p in pts)
            {
                double dx = p[0] - mx, dy = p[1] - my, w = p[2];
                cxx += w * dx * dx; cxy += w * dx * dy; cyy += w * dy * dy;
            }
            cxx /= sumW; cxy /= sumW; cyy /= sumW;
            res.AngleRad = 0.5 * Math.Atan2(2.0 * cxy, cxx - cyy);
            double c = Math.Cos(res.AngleRad), s = Math.Sin(res.AngleRad);
            double uMin = double.MaxValue, uMax = double.MinValue;
            double vMin = double.MaxValue, vMax = double.MinValue;
            foreach (double[] p in pts)
            {
                double dx = p[0] - mx, dy = p[1] - my;
                double u = dx * c + dy * s;
                double v = -dx * s + dy * c;
                if (u < uMin) uMin = u; if (u > uMax) uMax = u;
                if (v < vMin) vMin = v; if (v > vMax) vMax = v;
            }
            res.OrientedLengthIn = Math.Max(0.5, uMax - uMin);
            res.OrientedWidthIn = Math.Max(0.5, vMax - vMin);
            return res;
        }

        private static bool ClassifySubBodyVertical(string grainMode, string alignmentMode, IFeature sub, double aspectThresh)
        {
            if (string.Equals(grainMode, "vertical", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(grainMode, "horizontal", StringComparison.OrdinalIgnoreCase)) return false;

            object sbxo = null;
            double[] sbx = null;
            if (sub.GetBox(ref sbxo)) sbx = sbxo as double[];
            if (sbx != null && sbx.Length == 6)
            {
                double sx = sbx[3] - sbx[0];
                double sy = sbx[4] - sbx[1];
                double sz = sbx[5] - sbx[2];
                double spanHoriz = string.Equals(alignmentMode, "angled_corner_face", StringComparison.OrdinalIgnoreCase)
                    ? Math.Sqrt(sx * sx + sz * sz)
                    : sx;
                return sy > aspectThresh * spanHoriz;
            }
            return false;
        }

        private static void ApplyAllBubingaAppearances(
            IModelDoc2 doc,
            IPartDoc part,
            Dictionary<string, object> texCfg,
            Dictionary<string, object> solidCfg,
            string exportDir,
            List<MeshTexturingTarget> meshTargets,
            bool applySolidBubinga,
            string textureModeOverride,
            int randomSeedOverride,
            SyncRunReport report)
        {
            string mode = ResolveTextureMode(texCfg, textureModeOverride);
            string p2mPath = GetString(texCfg, "p2m_path");
            int mappingType = (int)Math.Round(GetDouble(texCfg, "mapping_type", 4));

            int horizCount = 0;
            int vertCount = 0;
            foreach (MeshTexturingTarget mt in meshTargets)
            {
                if (mt.IsVerticalImage || Math.Abs(mt.RotationRad) > 0.785) vertCount++;
                else horizCount++;
            }
            if (report != null)
            {
                report.TextureModeUsed = mode;
                report.HorizBodiesTextured = horizCount;
                report.VertBodiesTextured = vertCount;
            }

            if (string.Equals(mode, "legacy_single", StringComparison.OrdinalIgnoreCase))
            {
                string texPath = GetString(texCfg, "legacy_texture_path");
                if (string.IsNullOrEmpty(texPath)) texPath = GetString(texCfg, "texture_path");
                double tileW = GetDouble(texCfg, "tile_width_in", 24.0) * MetersPerInch;
                double tileH = GetDouble(texCfg, "tile_height_in", 12.0) * MetersPerInch;

                int matCount = 0;
                List<object> hEnts = new List<object>();
                List<object> vEnts = new List<object>();
                foreach (MeshTexturingTarget mt in meshTargets)
                {
                    if (Math.Abs(mt.RotationRad) > 0.001)
                    {
                        List<object> single = new List<object>(1);
                        single.Add(mt.Feature);
                        AddMaterialGroup(doc, p2mPath, texPath, mappingType, tileW, tileH, mt.RotationRad, 0.0, 0.0, single);
                        matCount++;
                    }
                    else if (mt.IsVerticalImage) vEnts.Add(mt.Feature);
                    else hEnts.Add(mt.Feature);
                }
                if (hEnts.Count > 0)
                {
                    AddMaterialGroup(doc, p2mPath, texPath, mappingType, tileW, tileH, 0.0, 0.0, 0.0, hEnts);
                    matCount++;
                }
                if (vEnts.Count > 0)
                {
                    AddMaterialGroup(doc, p2mPath, texPath, mappingType, tileW, tileH, Math.PI * 0.5, 0.0, 0.0, vEnts);
                    matCount++;
                }

                if (applySolidBubinga)
                {
                    matCount += ApplySolidBubingaLegacy(doc, part, solidCfg, p2mPath, texPath, mappingType, tileW, tileH, report);
                }

                if (report != null) report.MaterialsAppliedCount = matCount;
                doc.Extension.UpdateRenderMaterialsInSceneGraph(true);
                return;
            }

            List<PanelStripSpec> allPanels = BubingaPanelChopper.EnsureChoppedPanels(texCfg, exportDir);
            if (allPanels.Count == 0)
            {
                throw new InvalidOperationException("No Bubinga panel strips were generated or configured under texture.panel_sheets.");
            }

            // Optional global heartwood uniformity filter (avoids very dark streaks & pale sapwood on all bodies)
            double pLumaMin = GetDouble(texCfg, "panel_luma_min", 0.0);
            double pLumaMax = GetDouble(texCfg, "panel_luma_max", 255.0);
            double pMaxColSpread = GetDouble(texCfg, "panel_max_col_spread", 255.0);
            double pMaxDarkFrac = GetDouble(texCfg, "panel_max_dark_fraction", 1.0);
            double pMaxSapFrac = GetDouble(texCfg, "panel_max_sapwood_fraction", 1.0);

            List<PanelStripSpec> panels = new List<PanelStripSpec>();
            foreach (PanelStripSpec ps in allPanels)
            {
                if (ps.MeanLuma >= pLumaMin &&
                    ps.MeanLuma <= pLumaMax &&
                    ps.ColLumaSpread <= pMaxColSpread &&
                    ps.DarkFraction <= pMaxDarkFrac &&
                    ps.SapwoodFraction <= pMaxSapFrac)
                {
                    panels.Add(ps);
                }
            }
            if (panels.Count < 3)
            {
                panels = allPanels;
            }
            if (report != null) report.PanelStripsCount = panels.Count;

            int seed = randomSeedOverride;
            if (seed < 0)
            {
                object seedObj;
                if (texCfg != null && texCfg.TryGetValue("random_seed", out seedObj) && seedObj != null)
                {
                    seed = Convert.ToInt32(seedObj, CultureInfo.InvariantCulture);
                }
                else
                {
                    seed = System.Environment.TickCount ^ Guid.NewGuid().GetHashCode();
                }
            }
            Random rng = new Random(seed);
            Dictionary<string, List<int>> decks = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            int appliedCount = 0;

            foreach (MeshTexturingTarget mt in meshTargets)
            {
                PanelStripSpec ps = PickMatchingPanel(panels, decks, mt.LengthAlongGrainIn, mt.WidthCrossGrainIn, rng);
                string imgPath = mt.IsVerticalImage ? ps.VertImagePath : ps.HorizImagePath;
                double wIn = mt.IsVerticalImage ? ps.WidthIn : ps.HeightIn;
                double hIn = mt.IsVerticalImage ? ps.HeightIn : ps.WidthIn;
                double wM = wIn * MetersPerInch;
                double hM = hIn * MetersPerInch;
                double xPosM = rng.NextDouble() * wM;
                double yPosM = rng.NextDouble() * hM;

                List<object> single = new List<object>(1);
                single.Add(mt.Feature);
                AddMaterialGroup(doc, p2mPath, imgPath, mappingType, wM, hM, mt.RotationRad, xPosM, yPosM, single);
                appliedCount++;
            }

            if (applySolidBubinga)
            {
                appliedCount += ApplySolidBubingaPanelStrips(doc, part, texCfg, solidCfg, exportDir, panels, decks, p2mPath, mappingType, rng, report);
            }

            if (report != null) report.MaterialsAppliedCount = appliedCount;
            doc.Extension.UpdateRenderMaterialsInSceneGraph(true);
        }

        private static int ApplySolidBubingaPanelStrips(
            IModelDoc2 doc,
            IPartDoc part,
            Dictionary<string, object> texCfg,
            Dictionary<string, object> solidCfg,
            string exportDir,
            List<PanelStripSpec> panels,
            Dictionary<string, List<int>> decks,
            string p2mPath,
            int mappingType,
            Random rng,
            SyncRunReport report)
        {
            int applied = 0;
            Dictionary<string, IBody2> bodyMap = BuildSolidBodyMap(part);

            // 1. Glue-up bodies (2-3 panels composited across board width)
            foreach (object go in GetList(solidCfg, "glue_up_bodies"))
            {
                Dictionary<string, object> gd = go as Dictionary<string, object>;
                if (gd == null) continue;
                string bName = GetString(gd, "body_name");
                IBody2 body;
                if (!bodyMap.TryGetValue(bName, out body)) continue;

                string orient = GetString(gd, "orientation", "xy_primary_axis");
                int panelCnt = Math.Max(2, (int)Math.Round(GetDouble(gd, "panel_count", 2)));
                double[] bx = GetBodyBoxIn(body);
                double sx = bx[3] - bx[0], sy = bx[4] - bx[1], sz = bx[5] - bx[2];

                double targetLenIn = sx;
                double targetWidIn = sy;
                bool verticalImage = false;
                double rotRad = 0.0;
                double xPosM = 0.0;
                double yPosM = 0.0;

                if (string.Equals(orient, "xz_horizontal_x", StringComparison.OrdinalIgnoreCase))
                {
                    // Table top: horizontal along X (75"), glued across Z (14")
                    targetLenIn = sx;
                    targetWidIn = sz;
                    verticalImage = false;
                    rotRad = 0.0;
                    // Align glue-up width with Z midpoint of table top
                    yPosM = 0.5 * (bx[2] + bx[5]) * MetersPerInch - 0.5 * targetWidIn * MetersPerInch;
                }
                else if (string.Equals(orient, "yz_vertical_y", StringComparison.OrdinalIgnoreCase))
                {
                    // Left cover panel: SOLIDWORKS MappingType=4 on YZ maps U along Y and V along Z
                    targetLenIn = sy;
                    targetWidIn = sz;
                    verticalImage = false;
                    rotRad = 0.0;
                    xPosM = -bx[1] * MetersPerInch;
                    yPosM = 0.5 * (bx[2] + bx[5]) * MetersPerInch - 0.5 * targetWidIn * MetersPerInch;
                }
                else if (string.Equals(orient, "xy_horizontal", StringComparison.OrdinalIgnoreCase))
                {
                    // Horizontal XY panel/glue-up (e.g. top filler split cover panels[1..2])
                    targetLenIn = sx;
                    targetWidIn = sy;
                    verticalImage = false;
                    rotRad = 0.0;
                    yPosM = bx[1] * MetersPerInch;
                }
                else
                {
                    // XY curved/angled door rail: align along 2D XY PCA primary axis
                    PcaResult2D pca = ComputeSolidBodyPrimaryAxisXY(body);
                    targetLenIn = pca.OrientedLengthIn;
                    targetWidIn = pca.OrientedWidthIn;
                    verticalImage = false;
                    rotRad = pca.AngleRad;
                }

                string slug = MakeSafeSlug(bName);
                double outWIn, outHIn;
                string gluePath = BubingaPanelChopper.ComposeGlueUpImage(
                    panels, texCfg, exportDir, slug, panelCnt, targetLenIn, targetWidIn, verticalImage, rng, out outWIn, out outHIn);

                List<object> ents = new List<object>(1);
                ents.Add(body);
                AddMaterialGroup(doc, p2mPath, gluePath, mappingType, outWIn * MetersPerInch, outHIn * MetersPerInch, rotRad, xPosM, yPosM, ents);
                applied++;
                if (report != null) report.SolidGlueUpsTextured++;
            }

            // 2. Single solid Bubinga bodies (face frame rails, stiles, corner, stair edge, rear cover)
            foreach (object so in GetList(solidCfg, "single_bodies"))
            {
                Dictionary<string, object> sd = so as Dictionary<string, object>;
                if (sd == null) continue;
                string bName = GetString(sd, "body_name");
                IBody2 body;
                if (!bodyMap.TryGetValue(bName, out body)) continue;

                string grain = GetString(sd, "grain", "horizontal");
                bool isVert = string.Equals(grain, "vertical", StringComparison.OrdinalIgnoreCase);
                double[] bx = GetBodyBoxIn(body);
                double sx = bx[3] - bx[0], sy = bx[4] - bx[1], sz = bx[5] - bx[2];
                double spanHoriz = Math.Max(sx, sz);
                double lenIn = isVert ? sy : spanHoriz;
                double widIn = isVert ? Math.Min(sx, sz) : sy;
                if (widIn < 1.0) widIn = Math.Max(sx, Math.Min(sy, sz));

                PanelStripSpec ps = PickMatchingPanel(panels, decks, lenIn, widIn, rng);
                string imgPath = isVert ? ps.VertImagePath : ps.HorizImagePath;
                double wM = (isVert ? ps.WidthIn : ps.HeightIn) * MetersPerInch;
                double hM = (isVert ? ps.HeightIn : ps.WidthIn) * MetersPerInch;

                List<object> ents = new List<object>(1);
                ents.Add(body);
                double xPosM = isVert ? rng.NextDouble() * wM : -bx[0] * MetersPerInch;
                double yPosM = isVert ? -bx[1] * MetersPerInch : rng.NextDouble() * hM;
                AddMaterialGroup(doc, p2mPath, imgPath, mappingType, wM, hM, 0.0, xPosM, yPosM, ents);
                applied++;
                if (report != null) report.SolidSingleTextured++;
            }

            // 3. Single Bubinga features (e.g. top filler on split cover panels[1])
            foreach (object fo in GetList(solidCfg, "single_features"))
            {
                Dictionary<string, object> fd = fo as Dictionary<string, object>;
                if (fd == null) continue;
                string fName = GetString(fd, "feature_name");
                IFeature feat = (IFeature)part.FeatureByName(fName);
                if (feat == null) continue;

                string grain = GetString(fd, "grain", "vertical");
                bool isVert = string.Equals(grain, "vertical", StringComparison.OrdinalIgnoreCase);
                object fbxo = null;
                double[] fbx = null;
                if (feat.GetBox(ref fbxo)) fbx = fbxo as double[];
                double sx = (fbx != null && fbx.Length == 6) ? (fbx[3] - fbx[0]) / MetersPerInch : 5.0;
                double sy = (fbx != null && fbx.Length == 6) ? (fbx[4] - fbx[1]) / MetersPerInch : 10.0;
                double lenIn = isVert ? sy : sx;
                double widIn = isVert ? sx : sy;

                PanelStripSpec ps = PickMatchingPanel(panels, decks, lenIn, widIn, rng);
                string imgPath = isVert ? ps.VertImagePath : ps.HorizImagePath;
                double wM = (isVert ? ps.WidthIn : ps.HeightIn) * MetersPerInch;
                double hM = (isVert ? ps.HeightIn : ps.WidthIn) * MetersPerInch;

                List<object> ents = new List<object>(1);
                ents.Add(feat);
                AddMaterialGroup(doc, p2mPath, imgPath, mappingType, wM, hM, 0.0, rng.NextDouble() * wM, rng.NextDouble() * hM, ents);
                applied++;
                if (report != null) report.SolidSingleTextured++;
            }

            return applied;
        }

        private static int ApplySolidBubingaLegacy(
            IModelDoc2 doc,
            IPartDoc part,
            Dictionary<string, object> solidCfg,
            string p2mPath,
            string texPath,
            int mappingType,
            double tileW,
            double tileH,
            SyncRunReport report)
        {
            int applied = 0;
            Dictionary<string, IBody2> bodyMap = BuildSolidBodyMap(part);
            List<object> hEnts = new List<object>();
            List<object> vEnts = new List<object>();

            foreach (object go in GetList(solidCfg, "glue_up_bodies"))
            {
                Dictionary<string, object> gd = go as Dictionary<string, object>;
                if (gd == null) continue;
                IBody2 body;
                if (!bodyMap.TryGetValue(GetString(gd, "body_name"), out body)) continue;
                string orient = GetString(gd, "orientation", "xy_primary_axis");
                if (string.Equals(orient, "xy_primary_axis", StringComparison.OrdinalIgnoreCase))
                {
                    PcaResult2D pca = ComputeSolidBodyPrimaryAxisXY(body);
                    List<object> single = new List<object>(1);
                    single.Add(body);
                    AddMaterialGroup(doc, p2mPath, texPath, mappingType, tileW, tileH, pca.AngleRad, 0.0, 0.0, single);
                    applied++;
                }
                else hEnts.Add(body);
                if (report != null) report.SolidGlueUpsTextured++;
            }

            foreach (object so in GetList(solidCfg, "single_bodies"))
            {
                Dictionary<string, object> sd = so as Dictionary<string, object>;
                if (sd == null) continue;
                IBody2 body;
                if (!bodyMap.TryGetValue(GetString(sd, "body_name"), out body)) continue;
                if (string.Equals(GetString(sd, "grain", "horizontal"), "vertical", StringComparison.OrdinalIgnoreCase)) vEnts.Add(body);
                else hEnts.Add(body);
                if (report != null) report.SolidSingleTextured++;
            }

            foreach (object fo in GetList(solidCfg, "single_features"))
            {
                Dictionary<string, object> fd = fo as Dictionary<string, object>;
                if (fd == null) continue;
                IFeature feat = (IFeature)part.FeatureByName(GetString(fd, "feature_name"));
                if (feat == null) continue;
                if (string.Equals(GetString(fd, "grain", "vertical"), "vertical", StringComparison.OrdinalIgnoreCase)) vEnts.Add(feat);
                else hEnts.Add(feat);
                if (report != null) report.SolidSingleTextured++;
            }

            if (hEnts.Count > 0) { AddMaterialGroup(doc, p2mPath, texPath, mappingType, tileW, tileH, 0.0, 0.0, 0.0, hEnts); applied++; }
            if (vEnts.Count > 0) { AddMaterialGroup(doc, p2mPath, texPath, mappingType, tileW, tileH, Math.PI * 0.5, 0.0, 0.0, vEnts); applied++; }
            return applied;
        }

        private static Dictionary<string, IBody2> BuildSolidBodyMap(IPartDoc part)
        {
            Dictionary<string, IBody2> map = new Dictionary<string, IBody2>(StringComparer.Ordinal);
            object[] bodies = (object[])part.GetBodies2((int)swBodyType_e.swSolidBody, false);
            if (bodies != null)
            {
                foreach (object bo in bodies)
                {
                    IBody2 b = (IBody2)bo;
                    map[b.Name] = b;
                }
            }
            return map;
        }

        private static string MakeSafeSlug(string name)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in name.ToLowerInvariant())
            {
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) sb.Append(c);
                else if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
            }
            return sb.ToString().Trim('_');
        }

        private static PanelStripSpec PickMatchingPanel(
            List<PanelStripSpec> panels,
            Dictionary<string, List<int>> decks,
            double lengthAlongGrainIn,
            double widthCrossGrainIn,
            Random rng)
        {
            bool allowNarrow = widthCrossGrainIn <= 2.35;
            bool needLong = lengthAlongGrainIn > 25.5;

            List<int> candidates = new List<int>();
            for (int i = 0; i < panels.Count; i++)
            {
                PanelStripSpec p = panels[i];
                bool widthOk = allowNarrow ? (p.WidthIn >= 1.8) : (p.WidthIn >= 3.95);
                bool lenOk = !needLong || (p.HeightIn >= lengthAlongGrainIn * 0.92);
                if (widthOk && lenOk) candidates.Add(i);
            }
            if (candidates.Count == 0)
            {
                for (int i = 0; i < panels.Count; i++)
                {
                    PanelStripSpec p = panels[i];
                    if (allowNarrow || p.WidthIn >= 3.95) candidates.Add(i);
                }
            }
            if (candidates.Count == 0)
            {
                for (int i = 0; i < panels.Count; i++) candidates.Add(i);
            }

            string deckKey = (allowNarrow ? "N_" : "W_") + (needLong ? "L" : "S");
            List<int> deck;
            if (!decks.TryGetValue(deckKey, out deck))
            {
                deck = new List<int>();
                decks[deckKey] = deck;
            }
            if (deck.Count == 0)
            {
                deck.AddRange(candidates);
                for (int i = deck.Count - 1; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    int tmp = deck[i]; deck[i] = deck[j]; deck[j] = tmp;
                }
            }
            int last = deck.Count - 1;
            int chosenIdx = deck[last];
            deck.RemoveAt(last);
            return panels[chosenIdx];
        }

        private static void AddMaterialGroup(
            IModelDoc2 doc,
            string p2mPath,
            string texPath,
            int mappingType,
            double widthM,
            double heightM,
            double rotRad,
            double xPosM,
            double yPosM,
            List<object> entities)
        {
            IModelDocExtension ext = doc.Extension;
            RenderMaterial rm = (RenderMaterial)ext.CreateRenderMaterial(p2mPath);
            if (rm == null) throw new InvalidOperationException("CreateRenderMaterial failed for '" + p2mPath + "'.");

            if (!string.IsNullOrEmpty(texPath) && File.Exists(texPath))
            {
                rm.TextureFilename = texPath;
            }
            rm.MappingType = mappingType;
            rm.FixedAspectRatio = true;
            rm.Width = widthM;
            rm.Height = heightM;
            double rotDeg = (rotRad * 180.0 / Math.PI) % 360.0;
            if (rotDeg < 0.0) rotDeg += 360.0;
            rm.RotationAngle = rotDeg;
            if (xPosM != 0.0) rm.XPosition = xPosM;
            if (yPosM != 0.0) rm.YPosition = yPosM;
            rm.DoubleSided = true;
            rm.Ambient = 1.0;
            rm.Diffuse = 1.0;
            rm.Specular = 0.5;
            rm.Glossy = 0.1;
            rm.ColorForm = 4;
            rm.PrimaryColor = 16777215;

            foreach (object ent in entities)
            {
                rm.AddEntity(ent);
            }

            int id1 = 0, id2 = 0;
            ext.AddDisplayStateSpecificRenderMaterial(rm, (int)swDisplayStateOpts_e.swThisDisplayState, null, out id1, out id2);
        }

        private static int DeleteBubingaAndMeshRenderMaterials(
            IModelDoc2 doc,
            HashSet<string> targetContainerNames,
            Dictionary<string, object> solidCfg)
        {
            HashSet<string> targetSubNames = null;
            if (targetContainerNames != null)
            {
                targetSubNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                IFeature cf = (IFeature)doc.FirstFeature();
                while (cf != null)
                {
                    if (string.Equals(cf.GetTypeName2(), "MeshFeatureContainer", StringComparison.OrdinalIgnoreCase) &&
                        targetContainerNames.Contains(cf.Name))
                    {
                        targetSubNames.Add(cf.Name);
                        IFeature sub = (IFeature)cf.GetFirstSubFeature();
                        while (sub != null)
                        {
                            targetSubNames.Add(sub.Name);
                            sub = (IFeature)sub.GetNextSubFeature();
                        }
                    }
                    cf = (IFeature)cf.GetNextFeature();
                }
            }

            HashSet<string> solidBubingaBodies = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> solidBubingaFeatures = new HashSet<string>(StringComparer.Ordinal);
            if (solidCfg != null)
            {
                foreach (object go in GetList(solidCfg, "glue_up_bodies"))
                {
                    Dictionary<string, object> gd = go as Dictionary<string, object>;
                    if (gd != null) solidBubingaBodies.Add(GetString(gd, "body_name"));
                }
                foreach (object so in GetList(solidCfg, "single_bodies"))
                {
                    Dictionary<string, object> sd = so as Dictionary<string, object>;
                    if (sd != null) solidBubingaBodies.Add(GetString(sd, "body_name"));
                }
                foreach (object fo in GetList(solidCfg, "single_features"))
                {
                    Dictionary<string, object> fd = fo as Dictionary<string, object>;
                    if (fd != null) solidBubingaFeatures.Add(GetString(fd, "feature_name"));
                }
                foreach (object cfo in GetList(solidCfg, "cleanup_features"))
                {
                    if (cfo != null) solidBubingaFeatures.Add(cfo.ToString());
                }

                // Clear any existing Feature/Body/Face-level material overrides on targeted Bubinga components
                IPartDoc part = (IPartDoc)doc;
                Dictionary<string, IBody2> bodyMap = BuildSolidBodyMap(part);
                foreach (string bName in solidBubingaBodies)
                {
                    IBody2 b;
                    if (!bodyMap.TryGetValue(bName, out b)) continue;
                    try { b.RemoveMaterialProperty((int)swInConfigurationOpts_e.swAllConfiguration, null); } catch { }
                    try { b.RemoveMaterialProperty((int)swInConfigurationOpts_e.swThisConfiguration, null); } catch { }
                    object[] faces = b.GetFaces() as object[];
                    if (faces != null)
                    {
                        foreach (object fo in faces)
                        {
                            IFace2 fc = fo as IFace2;
                            if (fc == null) continue;
                            try { fc.RemoveMaterialProperty2((int)swInConfigurationOpts_e.swAllConfiguration, null); } catch { }
                            try { fc.RemoveMaterialProperty(); } catch { }
                        }
                    }
                }
                foreach (string fName in solidBubingaFeatures)
                {
                    IFeature feat = part.FeatureByName(fName) as IFeature;
                    if (feat == null) continue;
                    try { feat.RemoveMaterialProperty2((int)swInConfigurationOpts_e.swAllConfiguration, null); } catch { }
                    try { feat.RemoveMaterialProperty(); } catch { }
                }
            }

            int deleted = 0;
            IModelDocExtension ext = doc.Extension;
            object[] rms = (object[])ext.GetRenderMaterials2((int)swDisplayStateOpts_e.swThisDisplayState, null);
            if (rms == null) return 0;
            foreach (object rmo in rms)
            {
                IRenderMaterial rm = rmo as IRenderMaterial;
                if (rm == null) continue;

                int count = rm.GetEntitiesCount();
                bool shouldDelete = (count == 0);

                if (!shouldDelete && count > 0)
                {
                    object[] ents = null;
                    try { ents = (object[])rm.GetEntities(); } catch { ents = null; }
                    if (ents != null && ents.Length > 0)
                    {
                        bool hasPartRoot = false;
                        bool allMesh = true;
                        bool matchesMeshTarget = (targetSubNames == null);
                        bool allConfiguredSolidBubinga = (solidCfg != null);

                        foreach (object eo in ents)
                        {
                            if (eo is IPartDoc || eo is IModelDoc2)
                            {
                                hasPartRoot = true;
                                allMesh = false;
                                allConfiguredSolidBubinga = false;
                                break;
                            }
                            IFeature ef = eo as IFeature;
                            if (ef != null)
                            {
                                string tName = ef.GetTypeName2();
                                bool isMesh = string.Equals(tName, "MeshBodyFeature", StringComparison.OrdinalIgnoreCase) ||
                                              string.Equals(tName, "MeshFeatureContainer", StringComparison.OrdinalIgnoreCase);
                                if (!isMesh)
                                {
                                    allMesh = false;
                                }
                                else if (targetSubNames != null && targetSubNames.Contains(ef.Name))
                                {
                                    matchesMeshTarget = true;
                                }
                                if (!isMesh && !solidBubingaFeatures.Contains(ef.Name))
                                {
                                    allConfiguredSolidBubinga = false;
                                }
                            }
                            else if (eo is IBody2)
                            {
                                allMesh = false;
                                if (!solidBubingaBodies.Contains(((IBody2)eo).Name)) allConfiguredSolidBubinga = false;
                            }
                            else if (eo is IFace2)
                            {
                                allMesh = false;
                                IBody2 pb = ((IFace2)eo).GetBody() as IBody2;
                                if (pb == null || !solidBubingaBodies.Contains(pb.Name)) allConfiguredSolidBubinga = false;
                            }
                            else
                            {
                                allMesh = false;
                                allConfiguredSolidBubinga = false;
                            }
                        }

                        if (!hasPartRoot)
                        {
                            if (allMesh && matchesMeshTarget)
                            {
                                shouldDelete = true;
                            }
                            else if (solidCfg != null)
                            {
                                string texLower = (rm.TextureFilename ?? "").ToLowerInvariant();
                                string fileLower = (rm.FileName ?? "").ToLowerInvariant();
                                bool isProtectedSpecies = texLower.Contains("maple") || texLower.Contains("shiplap") || fileLower.Contains("color.p2m");
                                bool isBubingaAsset = !isProtectedSpecies && (texLower.Contains("bubinga") || texLower.Contains("glueup_") || texLower.Contains("panel_") || fileLower.Contains("bubinga"));
                                if (isBubingaAsset || allConfiguredSolidBubinga) shouldDelete = true;
                            }
                        }
                    }
                }

                if (shouldDelete)
                {
                    int id1 = 0, id2 = 0;
                    rm.GetMaterialIds(out id1, out id2);
                    try { rm.RemoveAllEntities(); } catch { }
                    bool ok = false;
                    try
                    {
                        ok = ext.DeleteDisplayStateSpecificRenderMaterial(new int[] { id1 }, new int[] { id2 });
                    }
                    catch { }
                    try
                    {
                        if (ext.DeleteRenderMaterial(id1, true)) ok = true;
                    }
                    catch { }
                    if (ok) deleted++;
                }
            }
            ext.UpdateRenderMaterialsInSceneGraph(true);
            return deleted;
        }

        private static int DeleteOrphanedRenderMaterials(IModelDoc2 doc)
        {
            int deleted = 0;
            IModelDocExtension ext = doc.Extension;
            object[] rms = (object[])ext.GetRenderMaterials2((int)swDisplayStateOpts_e.swThisDisplayState, null);
            if (rms == null) return 0;
            foreach (object rmo in rms)
            {
                IRenderMaterial rm = rmo as IRenderMaterial;
                if (rm == null) continue;
                if (rm.GetEntitiesCount() == 0)
                {
                    int id1 = 0, id2 = 0;
                    rm.GetMaterialIds(out id1, out id2);
                    try
                    {
                        if (ext.DeleteDisplayStateSpecificRenderMaterial(id1, id2)) deleted++;
                    }
                    catch { }
                }
            }
            return deleted;
        }

        private static HashSet<string> GetContainerNames(IModelDoc2 doc)
        {
            HashSet<string> set = new HashSet<string>(StringComparer.Ordinal);
            IFeature f = (IFeature)doc.FirstFeature();
            while (f != null)
            {
                if (string.Equals(f.GetTypeName2(), "MeshFeatureContainer", StringComparison.OrdinalIgnoreCase))
                {
                    set.Add(f.Name);
                }
                f = (IFeature)f.GetNextFeature();
            }
            return set;
        }

        private static IFeature FindNewContainer(IModelDoc2 doc, HashSet<string> existing)
        {
            IFeature lastNew = null;
            IFeature f = (IFeature)doc.FirstFeature();
            while (f != null)
            {
                if (string.Equals(f.GetTypeName2(), "MeshFeatureContainer", StringComparison.OrdinalIgnoreCase) && !existing.Contains(f.Name))
                {
                    lastNew = f;
                }
                f = (IFeature)f.GetNextFeature();
            }
            return lastNew;
        }

        private static IModelDoc2 EnsurePartOpenAndActive(ISldWorks swApp, string partPath)
        {
            IModelDoc2 active = (IModelDoc2)swApp.ActiveDoc;
            if (active != null && string.Equals(active.GetPathName(), partPath, StringComparison.OrdinalIgnoreCase))
            {
                return active;
            }
            object docsObj = swApp.GetDocuments();
            if (docsObj is object[])
            {
                foreach (object d in (object[])docsObj)
                {
                    IModelDoc2 md = d as IModelDoc2;
                    if (md != null && string.Equals(md.GetPathName(), partPath, StringComparison.OrdinalIgnoreCase))
                    {
                        int actErr = 0;
                        swApp.ActivateDoc3(md.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr);
                        return md;
                    }
                }
            }
            if (!File.Exists(partPath)) throw new FileNotFoundException("Part not found: " + partPath);
            int openErr = 0, openWarn = 0;
            IModelDoc2 opened = (IModelDoc2)swApp.OpenDoc6(partPath, (int)swDocumentTypes_e.swDocPART, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref openErr, ref openWarn);
            if (opened == null) throw new InvalidOperationException("Failed to open '" + partPath + "' (err=" + openErr + ").");
            return opened;
        }

        private static double[,] Identity3()
        {
            return new double[,] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
        }

        private static string GetString(Dictionary<string, object> d, string key, string defVal = "")
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return v.ToString();
            return defVal;
        }

        private static double GetDouble(Dictionary<string, object> d, string key, double defVal)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToDouble(v, CultureInfo.InvariantCulture);
            return defVal;
        }

        private static bool GetBool(Dictionary<string, object> d, string key, bool defVal)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToBoolean(v, CultureInfo.InvariantCulture);
            return defVal;
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v is Dictionary<string, object>) return (Dictionary<string, object>)v;
            return new Dictionary<string, object>();
        }

        private static List<object> GetList(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v is object[]) return new List<object>((object[])v);
            if (d != null && d.TryGetValue(key, out v) && v is System.Collections.ArrayList)
            {
                List<object> l = new List<object>();
                foreach (object item in (System.Collections.ArrayList)v) l.Add(item);
                return l;
            }
            return new List<object>();
        }
    }
}
