using System.Text;
using System.Text.Json;
using static SmartDisplay.NativeMethods;

namespace SmartDisplay;

/// <summary>把扩展布局基线持久化到 baseline.json，供应用重启/系统重启后恢复原布局。</summary>
internal static class ConfigSnapshotStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        IncludeFields = true,
    };

    private sealed class Dto
    {
        public uint TopologyId;
        public string Signature = "";
        public DateTime CapturedAt;
        public PathDto[] Paths = Array.Empty<PathDto>();
        public ModeDto[] Modes = Array.Empty<ModeDto>();
    }

    private sealed class PathDto
    {
        public SourceDto Source = new();
        public TargetDto Target = new();
        public uint Flags;
    }

    private sealed class SourceDto
    {
        public uint AdapterLow;
        public int AdapterHigh;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    private sealed class TargetDto
    {
        public uint AdapterLow;
        public int AdapterHigh;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public uint RefreshNum;
        public uint RefreshDen;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    private sealed class ModeDto
    {
        public uint InfoType;
        public uint Id;
        public uint AdapterLow;
        public int AdapterHigh;
        public SourceMode SourceMode;
        public TargetMode TargetMode;
    }

    public static void Save(ConfigSnapshot snap)
    {
        if (snap == null || snap.Paths == null || snap.Paths.Length == 0) return;
        try
        {
            var dto = new Dto
            {
                TopologyId = snap.TopologyId,
                Signature = snap.Signature ?? "",
                CapturedAt = snap.CapturedAt,
                Paths = snap.Paths.Select(p => new PathDto
                {
                    Source = new SourceDto
                    {
                        AdapterLow = p.sourceInfo.adapterId.LowPart,
                        AdapterHigh = p.sourceInfo.adapterId.HighPart,
                        Id = p.sourceInfo.id,
                        ModeInfoIdx = p.sourceInfo.modeInfoIdx,
                        StatusFlags = p.sourceInfo.statusFlags,
                    },
                    Target = new TargetDto
                    {
                        AdapterLow = p.targetInfo.adapterId.LowPart,
                        AdapterHigh = p.targetInfo.adapterId.HighPart,
                        Id = p.targetInfo.id,
                        ModeInfoIdx = p.targetInfo.modeInfoIdx,
                        OutputTechnology = p.targetInfo.outputTechnology,
                        Rotation = p.targetInfo.rotation,
                        Scaling = p.targetInfo.scaling,
                        RefreshNum = p.targetInfo.refreshRate.Numerator,
                        RefreshDen = p.targetInfo.refreshRate.Denominator,
                        ScanLineOrdering = p.targetInfo.scanLineOrdering,
                        TargetAvailable = p.targetInfo.targetAvailable,
                        StatusFlags = p.targetInfo.statusFlags,
                    },
                    Flags = p.flags,
                }).ToArray(),
                Modes = snap.Modes.Select(m => new ModeDto
                {
                    InfoType = m.infoType,
                    Id = m.id,
                    AdapterLow = m.adapterId.LowPart,
                    AdapterHigh = m.adapterId.HighPart,
                    SourceMode = m.infoType == 1 ? m.sourceMode : default,
                    TargetMode = m.infoType == 2 ? m.targetMode : default,
                }).ToArray(),
            };
            Directory.CreateDirectory(AppPaths.BaseDir);
            string json = JsonSerializer.Serialize(dto, JsonOpts);
            string tmp = AppPaths.BaselinePath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, AppPaths.BaselinePath, true);
        }
        catch (Exception ex)
        {
            Logger.Warn("保存扩展布局基线失败: " + ex.Message);
        }
    }

    public static ConfigSnapshot Load()
    {
        try
        {
            if (!File.Exists(AppPaths.BaselinePath)) return null;
            var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(AppPaths.BaselinePath), JsonOpts);
            if (dto == null || dto.Paths == null || dto.Modes == null || dto.Paths.Length == 0 || dto.Modes.Length == 0) return null;
            foreach (var p in dto.Paths)
            {
                if (p.Source.ModeInfoIdx == 0xFFFFFFFF || p.Source.ModeInfoIdx >= dto.Modes.Length) return null;
                if (p.Target.ModeInfoIdx == 0xFFFFFFFF || p.Target.ModeInfoIdx >= dto.Modes.Length) return null;
            }
            var paths = dto.Paths.Select(p => new PathInfo
            {
                sourceInfo = new PathSourceInfo
                {
                    adapterId = new LUID { LowPart = p.Source.AdapterLow, HighPart = p.Source.AdapterHigh },
                    id = p.Source.Id,
                    modeInfoIdx = p.Source.ModeInfoIdx,
                    statusFlags = p.Source.StatusFlags,
                },
                targetInfo = new PathTargetInfo
                {
                    adapterId = new LUID { LowPart = p.Target.AdapterLow, HighPart = p.Target.AdapterHigh },
                    id = p.Target.Id,
                    modeInfoIdx = p.Target.ModeInfoIdx,
                    outputTechnology = p.Target.OutputTechnology,
                    rotation = p.Target.Rotation,
                    scaling = p.Target.Scaling,
                    refreshRate = new RATIONAL { Numerator = p.Target.RefreshNum, Denominator = p.Target.RefreshDen },
                    scanLineOrdering = p.Target.ScanLineOrdering,
                    targetAvailable = p.Target.TargetAvailable,
                    statusFlags = p.Target.StatusFlags,
                },
                flags = p.Flags,
            }).ToArray();
            var modes = dto.Modes.Select(m =>
            {
                var mi = new ModeInfo
                {
                    infoType = m.InfoType,
                    id = m.Id,
                    adapterId = new LUID { LowPart = m.AdapterLow, HighPart = m.AdapterHigh },
                };
                if (m.InfoType == 1) mi.sourceMode = m.SourceMode;
                else if (m.InfoType == 2) mi.targetMode = m.TargetMode;
                return mi;
            }).ToArray();
            var snap = new ConfigSnapshot
            {
                Paths = paths,
                Modes = modes,
                TopologyId = dto.TopologyId,
                Signature = dto.Signature ?? "",
                CapturedAt = dto.CapturedAt,
            };
            return snap;
        }
        catch (Exception ex)
        {
            Logger.Warn("读取扩展布局基线失败: " + ex.Message);
            return null;
        }
    }
}
