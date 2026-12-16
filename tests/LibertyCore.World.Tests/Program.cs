using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Ipc;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.Shared.World;
using LibertyCore.World.Configuration;
using LibertyCore.World.Networking;
using LibertyCore.World.Simulation;
using LibertyCore.World.Spatial;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LibertyCore.World.Tests;

internal static class Program
{
    private static int _passed;
    private static int _skipped;
    private static int _failed;

    private sealed class FixtureMissingException(string message) : Exception(message);

    private static void RequireFixture(string path)
    {
        if (!File.Exists(path))
        {
            throw new FixtureMissingException($"Live capture missing: {path}");
        }
    }

    public static async Task<int> Main(string[] args)
    {
        string repoRoot = FindRepoRoot();
        string pcapPath = Path.Combine(repoRoot, "captures", "tcp_10000-11000-11003_live_20261205_231357.pcapng");
        string floorGridPath = Path.Combine(repoRoot, "tools", "data", "nav_zone_20212.json");

        if (args.Length >= 3 && string.Equals(args[0], "--dump-range", StringComparison.OrdinalIgnoreCase))
        {
            int fromSeq = int.Parse(args[1]);
            int toSeq = int.Parse(args[2]);
            string targetPcap = args.Length >= 4 ? args[3] : pcapPath;
            IReadOnlyList<CapturedWorldFrame> all = PcapNgWorldStreamReader.ReadPort11000Frames(targetPcap, ushort.Parse(Environment.GetEnvironmentVariable("LC_PCAP_PORT") ?? "11000"));
            foreach (CapturedWorldFrame f in all.Where(x => x.SequenceIndex >= fromSeq && x.SequenceIndex <= toSeq))
            {
                string hex = f.Payload.Length <= 24 ? Convert.ToHexString(f.Payload) : Convert.ToHexString(f.Payload.AsSpan(0, 24)) + "...";
                Console.WriteLine($"  [{f.SequenceIndex,4}] t={f.TimestampMs,12:F1} {f.Direction,-3} 0x{f.Opcode:X8} ({f.Payload.Length,3}B) {hex}");
            }
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "--audit-chat", StringComparison.OrdinalIgnoreCase))
        {
            var all = PcapNgWorldStreamReader.ReadPort11000Frames(args[1]);
            Console.WriteLine($"Total frames in {Path.GetFileName(args[1])}: {all.Count}");
            var chatCandidates = new Dictionary<uint, List<(int Seq, int Len, string Hex, string Text)>>();
            foreach (var f in all)
            {
                if (f.Direction != PacketDirection.S2C) continue;
                if (f.Opcode is 0x12347A78u or 0x12346F68u or 0x12346F69u or 0x12346F77u or 0x12347179u or 0x12344A7Bu or 0x12344A7Cu or 0x12344A7Du or 0x12344A7Fu or 0x12344474u or 0x1234446Eu or 0x12347A7Bu or 0x12346E77u or 0x12344C79u or 0x12347F79u or 0x12344271u or 0x1234686Cu) continue;
                string utf8 = System.Text.Encoding.UTF8.GetString(f.Payload);
                // Look for messages containing spaces + letters or Hangul (chat messages)
                bool hasChatText = false;
                int run = 0, spaces = 0;
                foreach (char c in utf8)
                {
                    if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '\uAC00' && c <= '\uD7A3') || c == ' ')
                    {
                        run++;
                        if (c == ' ') spaces++;
                        if (run >= 10 && spaces >= 2) { hasChatText = true; break; }
                    }
                    else { run = 0; spaces = 0; }
                }
                if (hasChatText)
                {
                    if (!chatCandidates.TryGetValue(f.Opcode, out var list)) chatCandidates[f.Opcode] = list = [];
                    if (list.Count < 3)
                    {
                        string clean = new string(utf8.Select(c => c >= 32 && c != 127 ? c : '.').ToArray());
                        list.Add((f.SequenceIndex, f.Payload.Length, Convert.ToHexString(f.Payload.AsSpan(0, Math.Min(64, f.Payload.Length))), clean[..Math.Min(clean.Length, 100)]));
                    }
                }
            }
            Console.WriteLine($"S2C opcodes with chat-like text ({chatCandidates.Count}):");
            foreach (var kv in chatCandidates.OrderByDescending(k => k.Value.Count))
            {
                Console.WriteLine($"  0x{kv.Key:X8}:");
                foreach (var item in kv.Value)
                    Console.WriteLine($"    [{item.Seq,5}] ({item.Len,3}B) {item.Hex} | {item.Text}");
            }
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "--audit-interact", StringComparison.OrdinalIgnoreCase))
        {
            var all = PcapNgWorldStreamReader.ReadPort11000Frames(args[1]);
            var cat = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader().LoadWorldCatalogAsync(CancellationToken.None).GetAwaiter().GetResult();
            var npcByEid = new Dictionary<ulong, (int WireId, int CatId, string Name, int Seq)>();
            foreach (var f in all)
            {
                if (f.Direction == PacketDirection.S2C && f.Opcode == WorldOpcodes.ZoneNpcSpawnNotifyS2C)
                {
                    var sp = ZoneNpcSpawnNotify.Parser.ParseFrom(f.Payload);
                    int wid = sp.NpcTemplateId > 0 ? sp.NpcTemplateId : sp.ZoneNpcId;
                    int cid = wid >> 1;
                    cat.Npcs.TryGetValue(cid, out var t);
                    npcByEid[sp.EntityId] = (wid, cid, t?.DisplayName ?? t?.NameKey ?? $"#{cid}", f.SequenceIndex);
                }
            }

            Console.WriteLine("=== 1. Unique S2C 0x12347179 (PropInteract1S2C) targets ===");
            var seen7179 = new HashSet<ulong>();
            foreach (var f in all.Where(x => x.Direction == PacketDirection.S2C && x.Opcode == 0x12347179u))
            {
                var cis = new CodedInputStream(f.Payload);
                ulong eid = 0;
                uint tag;
                while ((tag = cis.ReadTag()) != 0)
                {
                    if (WireFormat.GetTagFieldNumber(tag) == 2 && WireFormat.GetTagWireType(tag) == WireFormat.WireType.Varint) eid = cis.ReadUInt64();
                    else cis.SkipLastField();
                }
                if (seen7179.Add(eid))
                {
                    string who = npcByEid.TryGetValue(eid, out var n) ? $"NPC:{n.Name}(cat={n.CatId})" : "PROP";
                    Console.WriteLine($"  [{f.SequenceIndex,5}] EID={eid,-10} {who,-40} ({f.Payload.Length}B) {Convert.ToHexString(f.Payload)}");
                }
            }

            Console.WriteLine("\n=== 2. Frames containing ASCII 'Waypoint' or 'GD_B01' or 'Castler' (non-0x12346F77) ===");
            foreach (var f in all.Where(x => x.Direction == PacketDirection.S2C && x.Opcode != 0x12346F77u))
            {
                string ascii = System.Text.Encoding.ASCII.GetString(f.Payload);
                if (ascii.Contains("Waypoint") || ascii.Contains("GD_B01") || ascii.Contains("GD_A06") || ascii.Contains("Castler"))
                {
                    string preview = new string(f.Payload.Take(80).Select(b => b >= 32 && b < 127 ? (char)b : '.').ToArray());
                    Console.WriteLine($"  [{f.SequenceIndex,5}] 0x{f.Opcode:X8} ({f.Payload.Length,4}B) {preview}");
                }
            }

            Console.WriteLine("\n=== 3. First 2 Merchant/Storage/Shop NPC spawns + 0x12346F69 ===");
            int shownM = 0;
            foreach (var f in all.Where(x => x.Direction == PacketDirection.S2C && x.Opcode == WorldOpcodes.ZoneNpcSpawnNotifyS2C))
            {
                var sp = ZoneNpcSpawnNotify.Parser.ParseFrom(f.Payload);
                int wid = sp.NpcTemplateId > 0 ? sp.NpcTemplateId : sp.ZoneNpcId;
                int cid = wid >> 1;
                if (!cat.Npcs.TryGetValue(cid, out var t)) continue;
                string nm = t.DisplayName ?? t.NameKey ?? "";
                if (!nm.Contains("Merchant", StringComparison.OrdinalIgnoreCase) && !nm.Contains("Storage", StringComparison.OrdinalIgnoreCase) && !nm.Contains("Manager", StringComparison.OrdinalIgnoreCase)) continue;
                if (nm.Contains("Remote", StringComparison.OrdinalIgnoreCase)) continue;
                if (++shownM > 2) break;
                Console.WriteLine($"  MERCHANT [{f.SequenceIndex}] EID={sp.EntityId} Cat={cid} Name={nm} ({f.Payload.Length}B):");
                var cis = new CodedInputStream(f.Payload);
                uint tag;
                while ((tag = cis.ReadTag()) != 0)
                {
                    int fn = WireFormat.GetTagFieldNumber(tag);
                    var wt = WireFormat.GetTagWireType(tag);
                    string val = wt switch
                    {
                        WireFormat.WireType.Varint => cis.ReadUInt64().ToString(),
                        WireFormat.WireType.Fixed32 => BitConverter.Int32BitsToSingle((int)cis.ReadFixed32()).ToString("F2"),
                        WireFormat.WireType.LengthDelimited => Convert.ToHexString(cis.ReadBytes().ToByteArray()),
                        _ => "skip"
                    };
                    if (val == "skip") cis.SkipLastField();
                    Console.WriteLine($"    #{fn,2} ({wt,-15}): {val}");
                }
            }

            Console.WriteLine("\n=== 4. Fountain (60648) & Waypoints (58834/118802/5706) 0x12346F69 frames ===");
            foreach (var f in all.Where(x => x.Direction == PacketDirection.S2C && x.Opcode == 0x12346F69u))
            {
                var cis = new CodedInputStream(f.Payload);
                if (cis.ReadTag() == 0x08)
                {
                    ulong eid = cis.ReadUInt64();
                    if (eid is 60648UL or 58834UL or 118802UL or 5706UL or 154244UL or 21464UL or 12684UL or 13294UL)
                    {
                        Console.WriteLine($"  [{f.SequenceIndex,5}] 0x12346F69 EID={eid,-8} ({f.Payload.Length,2}B) {Convert.ToHexString(f.Payload)}");
                    }
                }
            }

            Console.WriteLine("\n=== 5. Top-level fields of ZonePlayerLoadResponse (0x12347F79) ===");
            var loadFrame = all.FirstOrDefault(x => x.Direction == PacketDirection.S2C && x.Opcode == 0x12347F79u);
            if (loadFrame is not null)
            {
                var cis = new CodedInputStream(loadFrame.Payload);
                uint tag;
                var fieldSummary = new Dictionary<int, (int Count, int TotalBytes, string Sample)>();
                while ((tag = cis.ReadTag()) != 0)
                {
                    int fn = WireFormat.GetTagFieldNumber(tag);
                    var wt = WireFormat.GetTagWireType(tag);
                    string sample;
                    int sz = 0;
                    if (wt == WireFormat.WireType.Varint) { sample = cis.ReadUInt64().ToString(); sz = 8; }
                    else if (wt == WireFormat.WireType.LengthDelimited)
                    {
                        byte[] b = cis.ReadBytes().ToByteArray();
                        sz = b.Length;
                        sample = Convert.ToHexString(b.AsSpan(0, Math.Min(24, b.Length)));
                        if (fn is 85 or 137 or 176) Console.WriteLine($"  FULL #{fn} ({b.Length}B): {Convert.ToHexString(b)}");
                    }
                    else { cis.SkipLastField(); sample = wt.ToString(); sz = 4; }
                    if (fieldSummary.TryGetValue(fn, out var cur)) fieldSummary[fn] = (cur.Count + 1, cur.TotalBytes + sz, cur.Sample);
                    else fieldSummary[fn] = (1, sz, sample);
                }
                foreach (var kv in fieldSummary.OrderBy(k => k.Key))
                {
                    Console.WriteLine($"  #{kv.Key,3}: count={kv.Value.Count,4} bytes={kv.Value.TotalBytes,6} sample={kv.Value.Sample}");
                }
            }
            var c0168 = all.FirstOrDefault(x => x.Direction == PacketDirection.S2C && x.Opcode == 0x12340168u);
            if (c0168 is not null)
            {
                var cis = new CodedInputStream(c0168.Payload);
                var guids = new List<ulong>();
                uint tag;
                while ((tag = cis.ReadTag()) != 0)
                {
                    if (WireFormat.GetTagFieldNumber(tag) == 1 && WireFormat.GetTagWireType(tag) == WireFormat.WireType.LengthDelimited)
                    {
                        byte[] entry = cis.ReadBytes().ToByteArray();
                        var ecis = new CodedInputStream(entry);
                        uint etag;
                        while ((etag = ecis.ReadTag()) != 0)
                        {
                            if (WireFormat.GetTagFieldNumber(etag) == 1 && WireFormat.GetTagWireType(etag) == WireFormat.WireType.Varint)
                                guids.Add(ecis.ReadUInt64());
                            else ecis.SkipLastField();
                        }
                    }
                    else cis.SkipLastField();
                }
                Console.WriteLine($"0x12340168 GUID count: {guids.Count}");
                Console.WriteLine("GUIDS: " + string.Join(", ", guids.Select(g => $"0x{g:X16}UL")));
            }
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "--audit-npc-movement", StringComparison.OrdinalIgnoreCase))
        {
            var all = PcapNgWorldStreamReader.ReadPort11000Frames(args[1]);
            var cat = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader().LoadWorldCatalogAsync(CancellationToken.None).GetAwaiter().GetResult();
            var friendlyEids = new Dictionary<ulong, (int WireId, int CatId, string Name)>();
            var hostileEids = new HashSet<ulong>();
            var f69Eids = new Dictionary<ulong, string>();
            var moveLog = new Dictionary<ulong, List<(int Seq, double T, uint Op, float X, float Y, float Z, uint Heading, int Vx, int Vy, int Vz, uint Speed, uint Mode, uint U6)>>();

            foreach (var f in all)
            {
                if (f.Direction != PacketDirection.S2C) continue;
                if (f.Opcode == WorldOpcodes.ZoneNpcSpawnNotifyS2C)
                {
                    var sp = ZoneNpcSpawnNotify.Parser.ParseFrom(f.Payload);
                    int wid = sp.NpcTemplateId > 0 ? sp.NpcTemplateId : sp.ZoneNpcId;
                    int cid = wid >> 1;
                    bool isH = cat.Npcs.TryGetValue(cid, out var t) && t.IsHostile && t.MaxHp < 1_000_000;
                    if (isH) hostileEids.Add(sp.EntityId);
                    else friendlyEids[sp.EntityId] = (wid, cid, t?.DisplayName ?? t?.NameKey ?? $"#{cid}");
                }
                else if (f.Opcode == 0x12346F69u)
                {
                    var cis = new CodedInputStream(f.Payload);
                    if (cis.ReadTag() == 0x08)
                    {
                        ulong eid = cis.ReadUInt64();
                        f69Eids[eid] = Convert.ToHexString(f.Payload);
                    }
                }
                else if (f.Opcode == WorldOpcodes.ZoneMoveSyncS2C)
                {
                    var m = ZoneMoveSyncBroadcast.Parser.ParseFrom(f.Payload);
                    if (m.State?.Position is not null && friendlyEids.ContainsKey(m.EntityId))
                    {
                        if (!moveLog.TryGetValue(m.EntityId, out var list)) moveLog[m.EntityId] = list = [];
                        list.Add((f.SequenceIndex, f.TimestampMs, f.Opcode, m.State.Position.X, m.State.Position.Y, m.State.Position.Z, m.State.Heading, m.State.Velocity?.X ?? 0, m.State.Velocity?.Y ?? 0, m.State.Velocity?.Z ?? 0, m.Speed, m.MoveMode, unchecked((uint)m.UnknownField6)));
                    }
                }
                else if (f.Opcode == WorldOpcodes.ZoneNpcMoveToNotifyS2C)
                {
                    var m = ZoneNpcMoveToNotify.Parser.ParseFrom(f.Payload);
                    if (m.Transform?.Position is not null && friendlyEids.ContainsKey(m.EntityId))
                    {
                        if (!moveLog.TryGetValue(m.EntityId, out var list)) moveLog[m.EntityId] = list = [];
                        list.Add((f.SequenceIndex, f.TimestampMs, f.Opcode, m.Transform.Position.X, m.Transform.Position.Y, m.Transform.Position.Z, m.Transform.Heading, 0, 0, 0, 0, 0, 0));
                    }
                }
                else if (f.Opcode == WorldOpcodes.ZoneEntityStopS2C)
                {
                    var m = ZoneEntityStopBroadcast.Parser.ParseFrom(f.Payload);
                    if (m.Transform?.Position is not null && friendlyEids.ContainsKey(m.EntityId))
                    {
                        if (!moveLog.TryGetValue(m.EntityId, out var list)) moveLog[m.EntityId] = list = [];
                        list.Add((f.SequenceIndex, f.TimestampMs, f.Opcode, m.Transform.Position.X, m.Transform.Position.Y, m.Transform.Position.Z, m.Transform.Heading, 0, 0, 0, 0, m.Sequence, 0));
                    }
                }
            }

            Console.WriteLine($"Friendly NPCs: {friendlyEids.Count}, Hostile NPCs: {hostileEids.Count}");
            int f69Friendly = f69Eids.Keys.Count(k => friendlyEids.ContainsKey(k));
            int f69Hostile = f69Eids.Keys.Count(k => hostileEids.Contains(k));
            int f69Other = f69Eids.Count - f69Friendly - f69Hostile;
            Console.WriteLine($"0x12346F69 unique entities: total={f69Eids.Count}, friendly={f69Friendly}, hostile={f69Hostile}, other={f69Other}");

            foreach (var kv in moveLog.Where(x => x.Value.Count >= 5).Take(4))
            {
                var info = friendlyEids[kv.Key];
                Console.WriteLine($"\n=== Moving Friendly EID={kv.Key} ({info.Name}, Cat={info.CatId}) events={kv.Value.Count} ===");
                (float px, float py) prev = (0, 0);
                foreach (var e in kv.Value.Take(10))
                {
                    string dirStr = "";
                    if (prev.px != 0)
                    {
                        float dx = e.X - prev.px, dy = e.Y - prev.py;
                        if (dx * dx + dy * dy > 1.0f)
                        {
                            double deg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                            uint computed = unchecked((uint)((((int)Math.Round(Math.Atan2(dy, dx) * 65536.0 / Math.PI) % 131072) + 131072) % 131072));
                            int zigzagHeading = (int)((e.Heading >> 1) ^ (uint)(-(int)(e.Heading & 1)));
                            double hDegUnsigned = (e.Heading * 180.0) / 65536.0;
                            double hDegZigzag = (zigzagHeading * 180.0) / 32768.0;
                            dirStr = $" | dx={dx:F1},dy={dy:F1} atan2={deg:F1}deg compH={computed} wireH={e.Heading}(u={hDegUnsigned:F1}deg, zz={zigzagHeading}={hDegZigzag:F1}deg)";
                        }
                    }
                    Console.WriteLine($"  [{e.Seq,5}] t={e.T,9:F0} 0x{e.Op:X8} pos=({e.X:F1},{e.Y:F1},{e.Z:F1}) H={e.Heading} V=({e.Vx},{e.Vy},{e.Vz}) spd={e.Speed} mode={e.Mode} u6={e.U6}{dirStr}");
                    prev = (e.X, e.Y);
                }
            }
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "--diff-npc-spawn", StringComparison.OrdinalIgnoreCase))
        {
            var all = PcapNgWorldStreamReader.ReadPort11000Frames(args[1]);
            var cat = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader().LoadWorldCatalogAsync(CancellationToken.None).GetAwaiter().GetResult();
            int shownF = 0, shownH = 0;
            for (int i = 0; i < all.Count && (shownF < 3 || shownH < 3); i++)
            {
                var f = all[i];
                if (f.Direction != PacketDirection.S2C || f.Opcode != WorldOpcodes.ZoneNpcSpawnNotifyS2C) continue;
                var sp = ZoneNpcSpawnNotify.Parser.ParseFrom(f.Payload);
                int cid = (sp.NpcTemplateId > 0 ? sp.NpcTemplateId : sp.ZoneNpcId) >> 1;
                bool isH = cat.Npcs.TryGetValue(cid, out var tmpl) && tmpl.IsHostile;
                if (isH && shownH >= 3) continue;
                if (!isH && shownF >= 3) continue;
                if (isH) shownH++; else shownF++;
                Console.WriteLine($"=== {(isH ? "HOSTILE" : "FRIENDLY")} [{f.SequenceIndex}] EID={sp.EntityId} WireTpl={sp.NpcTemplateId} CatId={cid} Name={tmpl?.DisplayName} ({f.Payload.Length}B) ===");
                var cis = new CodedInputStream(f.Payload);
                uint tag;
                while ((tag = cis.ReadTag()) != 0)
                {
                    int fn = WireFormat.GetTagFieldNumber(tag);
                    var wt = WireFormat.GetTagWireType(tag);
                    string val = wt switch
                    {
                        WireFormat.WireType.Varint => cis.ReadUInt64().ToString(),
                        WireFormat.WireType.Fixed32 => BitConverter.Int32BitsToSingle((int)cis.ReadFixed32()).ToString("F2"),
                        WireFormat.WireType.LengthDelimited => Convert.ToHexString(cis.ReadBytes().ToByteArray()),
                        _ => "skip"
                    };
                    if (val == "skip") cis.SkipLastField();
                    Console.WriteLine($"  #{fn,2} ({wt,-15}): {val}");
                }
                // Check next 5 frames for 0x12346F69 or 0x12347A78 on same entity
                for (int j = i + 1; j < Math.Min(all.Count, i + 10); j++)
                {
                    if (all[j].Opcode is 0x12346F69u or 0x12347A78u or 0x12347A53u)
                    {
                        var cis2 = new CodedInputStream(all[j].Payload);
                        if (cis2.ReadTag() == 0x08 && cis2.ReadUInt64() == sp.EntityId)
                        {
                            Console.WriteLine($"  FOLLOW [{all[j].SequenceIndex}] 0x{all[j].Opcode:X8} ({all[j].Payload.Length}B): {Convert.ToHexString(all[j].Payload)}");
                        }
                    }
                }
            }
            return 0;
        }

        if (args.Length >= 3 && string.Equals(args[0], "--dump-op", StringComparison.OrdinalIgnoreCase))
        {
            uint targetOp = Convert.ToUInt32(args[1].Replace("0x", "", StringComparison.OrdinalIgnoreCase), 16);
            string targetPcap = args[2];
            IReadOnlyList<CapturedWorldFrame> all = PcapNgWorldStreamReader.ReadPort11000Frames(targetPcap);
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].Opcode != targetOp) continue;
                Console.WriteLine($"=== Match [{all[i].SequenceIndex}] {all[i].Direction} 0x{all[i].Opcode:X8} ({all[i].Payload.Length}B) ===");
                for (int j = Math.Max(0, i - 2); j <= Math.Min(all.Count - 1, i + 10); j++)
                {
                    var f = all[j];
                    if (f.Opcode is 0x12347A78u or 0x12347A53u or 0x12344C78u or 0x12344C79u) continue;
                    string hex = f.Payload.Length <= 64 ? Convert.ToHexString(f.Payload) : Convert.ToHexString(f.Payload.AsSpan(0, 64)) + "...";
                    string ascii = new string(f.Payload.Select(b => b >= 32 && b < 127 ? (char)b : '.').ToArray());
                    Console.WriteLine($"  [{f.SequenceIndex,5}] t={f.TimestampMs,12:F1} {f.Direction,-3} 0x{f.Opcode:X8} ({f.Payload.Length,3}B) {hex} | {ascii[..Math.Min(ascii.Length, 48)]}");
                }
            }
            return 0;
        }

        if (args.Length >= 4 && string.Equals(args[0], "--export-op", StringComparison.OrdinalIgnoreCase))
        {
            // Writes every raw payload of one opcode to <outDir>/<seq>_<dir>_<opcode>.bin for offline protobuf decoding.
            uint targetOp = Convert.ToUInt32(args[1].Replace("0x", "", StringComparison.OrdinalIgnoreCase), 16);
            string outDir = args[3];
            Directory.CreateDirectory(outDir);
            int written = 0;
            foreach (CapturedWorldFrame f in PcapNgWorldStreamReader.ReadPort11000Frames(args[2], ushort.Parse(Environment.GetEnvironmentVariable("LC_PCAP_PORT") ?? "11000")).Where(x => x.Opcode == targetOp))
            {
                File.WriteAllBytes(Path.Combine(outDir, $"{f.SequenceIndex}_{f.Direction}_{f.Opcode:X8}.bin"), f.Payload);
                written++;
            }
            Console.WriteLine($"Exported {written} payload(s) of 0x{targetOp:X8} to {outDir}.");
            return 0;
        }

        if (args.Length >= 3 && string.Equals(args[0], "--extract-npcs", StringComparison.OrdinalIgnoreCase))
        {
            ExtractNpcsFromPcap(args[1], args[2]);
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "--dump-interactions", StringComparison.OrdinalIgnoreCase))
        {
            DumpInteractionsFromPcap(args[1]);
            return 0;
        }

        if (args.Contains("--diff-skillset", StringComparer.OrdinalIgnoreCase))
        {
            await DiffRetailSkillSetAsync(pcapPath);
            return 0;
        }

        if (args.Contains("--dump-timing", StringComparer.OrdinalIgnoreCase))
        {
            DumpRetailPcapTiming(pcapPath);
            return 0;
        }

        if (args.Contains("--export-spawns", StringComparer.OrdinalIgnoreCase))
        {
            ExportRetailSpawnsJson(repoRoot, pcapPath);
            return 0;
        }

        Console.WriteLine("======================================================================");
        Console.WriteLine(" LibertyCore.World Automated PCAP Parity Audit & Tutorial Replay Suite");
        Console.WriteLine("======================================================================");

        await RunTestAsync("1. Full 591-Frame PCAP Chronological Replay & Opcode Parity Audit", async () =>
        {
            RequireFixture(pcapPath);
            PcapAuditSummary audit = await PcapParityAuditor.RunFullPcapReplayAsync(pcapPath);
            Console.WriteLine($"   Captured: {audit.TotalCapturedFrames} frames ({audit.CapturedC2SCount} C2S / {audit.UniqueC2SOpcodes} unique, {audit.CapturedS2CCount} S2C / {audit.UniqueS2COpcodes} unique)");
            Console.WriteLine($"   Emitted : {audit.EmittedS2CCount} unpacked S2C frames ({audit.UniqueEmittedS2COpcodes} unique opcodes)");
            Console.WriteLine($"   Unhandled C2S opcodes: {audit.UnhandledC2SOpcodes.Count}");
            Console.WriteLine($"   Missing critical S2C milestones: {audit.MissingCriticalS2CMilestones.Count}");

            Assert(audit.CapturedC2SCount == 591, $"Expected 591 C2S frames, got {audit.CapturedC2SCount}");
            Assert(audit.UniqueC2SOpcodes == 56, $"Expected 56 unique C2S opcodes, got {audit.UniqueC2SOpcodes}");
            Assert(audit.UnhandledC2SOpcodes.Count == 0,
                $"Unhandled C2S opcodes: {string.Join(", ", audit.UnhandledC2SOpcodes.Select(x => $"0x{x:X8}"))}");
            Assert(audit.MissingCriticalS2CMilestones.Count == 0,
                $"Missing S2C milestones: {string.Join(", ", audit.MissingCriticalS2CMilestones)}");
        });

        await RunTestAsync("2. Combat Lifecycle, Precision Dash, Q Defense Block & Skill-Pending Clear", async () =>
        {
            (WorldPacketRouter router, WorldSimulationEngine sim, WorldSessionState session, Channel<RawPacketFrame> outbound, _) =
                await CreateEnteredTutorialSessionAsync();

            // Place player near first tutorial mob so melee/ranged skills are in range
            NpcRuntimeState firstMob = session.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2020018);
            session.X = firstMob.X - 180.0f;
            session.Y = firstMob.Y;
            session.Z = firstMob.Z;
            session.HasPlaintextPosition = true;
            session.CurrentTargetEntityId = firstMob.EntityId;

            // Verify verified basic-attack cast 0x12344473 costs 0 MP and does NOT block immediate RMB on GlobalCooldown
            int mpBeforeBasic = session.CurrentMp;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, BasicCastPayload()), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> basicFrames = DrainUnpacked(outbound);
            Assert(basicFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C), "Basic 0x12344473 cast must execute 0-MP LMB basic attack");
            Assert(session.CurrentMp == mpBeforeBasic, $"LMB basic attack must cost 0 MP (before={mpBeforeBasic}, after={session.CurrentMp})");

            // Immediate follow-up 0x12344457 (<450ms) must not emit a duplicate basic attack
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneSkillTriggerC2S, TriggerPayload()), outbound.Writer, CancellationToken.None);
            Assert(DrainUnpacked(outbound).Count == 0, "Follow-up 0x12344457 (<450ms) must not emit duplicate cast");

            // Enter the 200ms input-buffer tail of the LMB swing, then cast RMB Valiant Brawl -> must NOT be rejected by GlobalCooldown
            session.ActionLockUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(150);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(1897769536u, 1912351328u)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> rmbFrames = DrainUnpacked(outbound);
            Assert(rmbFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C), "RMB cast must emit 0x12344474");
            ZoneEntityCombatStateNotify castStart = ZoneEntityCombatStateNotify.Parser.ParseFrom(
                rmbFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C).Payload.Span);
            Assert(castStart.Transform is not null && castStart.PositionOnly is not null,
                "0x12344474 must include non-zero #7 Transform and #8 PositionOnly");
            Assert(castStart.StateHash == 1912351328u, $"Primary RMB must execute Valiant Brawl (1912351328u), got {castStart.StateHash}");
            RawPacketFrame? cdFrame = rmbFrames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C);
            Assert(cdFrame is not null, "Active skill cast must immediately emit 0x12346F72 radial hotbar cooldown");
            ZoneTutorialFeatureUnlockNotify cdNotify = ZoneTutorialFeatureUnlockNotify.Parser.ParseFrom(cdFrame!.Value.Payload.Span);
            Assert(cdNotify.Entries.Any(e => e.FeatureId == 120 && e.DurationMs > 0 && e.RemainingMs > 0),
                "RMB Valiant Brawl must emit 0x12346F72 cooldown for FeatureId=120 with positive DurationMs/RemainingMs");

            // Step simulation past cast duration -> verify SkillCastEnd (Flag2=0) clears "Skill pending"
            InvokeStepPendingPlayerHits(sim, session, outbound.Writer, DateTimeOffset.UtcNow.AddSeconds(3));
            IReadOnlyList<RawPacketFrame> endFrames = DrainUnpacked(outbound);
            RawPacketFrame? castEndFrame = endFrames.LastOrDefault(f => f.Opcode == WorldOpcodes.ZoneSkillCastEndNotifyS2C);
            RawPacketFrame? instEndFrame = endFrames.LastOrDefault(f => f.Opcode == WorldOpcodes.ZoneSkillInstanceEndNotifyS2C);
            Assert(castEndFrame is not null && instEndFrame is not null, "Must emit 0x1234444A + 0x1234443B cast-clear packets");
            Assert(ZoneSkillCastEndNotify.Parser.ParseFrom(castEndFrame!.Value.Payload.Span).Flag2 == 0, "0x1234444A Flag2 must be 0 to clear Skill pending");
            Assert(ZoneSkillInstanceEndNotify.Parser.ParseFrom(instEndFrame!.Value.Payload.Span).Flag2 == 0, "0x1234443B Flag2 must be 0 to clear Skill pending");

            // Verify Gate 1 secondary weapon lock: Y weapon swap & 57B skill casts MUST keep ActiveWeaponSlot=0 (Greatsword) while TutorialStage < 2
            session.TutorialStage = 0;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneWeaponSwapRequestC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            Assert(session.ActiveWeaponSlot == 0, "Gate 1 (TutorialStage < 2) must keep ActiveWeaponSlot locked to 0 (Greatsword)");
            DrainUnpacked(outbound);

            // Unlock Stage 2 (45_Tutorial_FI_WeaponSwap_00), then swap to Longbow (ActiveWeaponSlot=1) -> verify compact 10-entry 0x12346878, preserved cooldowns, & Q unlocked
            session.TutorialStage = 2;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneWeaponSwapRequestC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            Assert(session.ActiveWeaponSlot == 1, "WeaponSwap must switch to ActiveWeaponSlot=1 (Longbow) once TutorialStage >= 2");
            IReadOnlyList<RawPacketFrame> swapFrames = DrainUnpacked(outbound);
            ZoneActiveSkillBarNotify swapBar = ZoneActiveSkillBarNotify.Parser.ParseFrom(
                swapFrames.First(f => f.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C).Payload.Span);
            Assert(swapBar.Entries.Count == 10, $"WeaponSwap 0x12346878 must send compact 10-entry hotbar (got {swapBar.Entries.Count})");
            ZoneActiveSkillEntry? gsDefenseEntry = swapBar.Entries.FirstOrDefault(e => e.SkillId == 1926432504u);
            Assert(gsDefenseEntry is not null && gsDefenseEntry.UnknownField6 == 0,
                "Bound Q defense skill (1926432504u) must have UnknownField6=0 on Longbow so UE4 never shows weapon-mismatch error");
            ZoneTutorialFeatureUnlockNotify swapCd = ZoneTutorialFeatureUnlockNotify.Parser.ParseFrom(
                swapFrames.First(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C).Payload.Span);
            Assert(swapCd.Entries.Any(e => e.FeatureId == 120 && e.RemainingMs > 0),
                "WeaponSwap 0x12346F72 must preserve active hotbar cooldowns instead of zeroing them");

            int stamBefore = session.CurrentStamina;
            float preBlockX = session.X;
            float preBlockY = session.Y;
            float preBlockZ = session.Z;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(1926432504u, 1936926228u)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> blockFrames = DrainUnpacked(outbound);
            Assert(session.ActiveWeaponSlot == 0, "Casting Greatsword Q Iron Point Parry from Longbow must auto-swap ActiveWeaponSlot -> 0");
            Assert(session.CurrentStamina == stamBefore - 60, $"Q block must consume 60 stamina ({stamBefore} -> {session.CurrentStamina})");
            Assert(MathF.Abs(session.X - preBlockX) < 0.01f && MathF.Abs(session.Y - preBlockY) < 0.01f && MathF.Abs(session.Z - preBlockZ) < 0.01f,
                "Stationary Q defense block must NEVER translate player (X, Y, Z) coordinates");
            RawPacketFrame qCastRaw = blockFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C);
            ZoneEntityCombatStateNotify qCast = ZoneEntityCombatStateNotify.Parser.ParseFrom(qCastRaw.Payload.Span);
            Assert(qCast.StateHash == 1936926228u && qCast.DashMotion is null,
                "Q block must emit 0x12344474 with StateHash=1936926228u and null DashMotion");
            Assert(MathF.Abs(qCast.PositionOnly.Position.X - qCast.Transform.Position.X) < 0.01f &&
                   MathF.Abs(qCast.PositionOnly.Position.Y - qCast.Transform.Position.Y) < 0.01f,
                "Stationary Q block PositionOnly (#8) must equal Transform (#7) with zero offset");
        });

        await RunTestAsync("3. NPC Physics, Floor Z-Clamping & 5-State AI (No Teleports / No Z-Clipping)", async () =>
        {
            Assert(File.Exists(floorGridPath), $"Floor grid missing: {floorGridPath}");
            var grid = FloorElevationGrid.LoadFromDisk(floorGridPath);
            Assert(grid.TotalCellCount > 100, $"Expected >100 floor cells in zone_20212_floor.json, got {grid.TotalCellCount}");

            (_, WorldSimulationEngine sim, WorldSessionState session, Channel<RawPacketFrame> outbound, _) =
                await CreateEnteredTutorialSessionAsync();

            NpcRuntimeState mob = session.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2020018);
            session.X = mob.X + 600.0f;
            session.Y = mob.Y;
            session.Z = mob.Z;
            session.HasPlaintextPosition = true;
            mob.IsAggroed = true;
            mob.AiState = NpcAiState.Chase;

            float prevX = mob.X;
            float prevY = mob.Y;
            float prevZ = mob.Z;
            DateTimeOffset t = DateTimeOffset.UtcNow;
            for (int step = 0; step < 8; step++)
            {
                t = t.AddMilliseconds(260);
                InvokeStepTutorialNpcAi(sim, session, outbound.Writer, t);
                float moved2D = MathF.Sqrt(((mob.X - prevX) * (mob.X - prevX)) + ((mob.Y - prevY) * (mob.Y - prevY)));
                float movedZ = MathF.Abs(mob.Z - prevZ);
                Assert(moved2D <= 320.0f, $"NPC step {step} teleported {moved2D:F1}cm (>320cm)");
                Assert(movedZ <= 250.0f, $"NPC step {step} Z-snapped {movedZ:F1}cm (>250cm)");
                prevX = mob.X;
                prevY = mob.Y;
                prevZ = mob.Z;
            }

            IReadOnlyList<RawPacketFrame> aiFrames = DrainUnpacked(outbound);
            Assert(aiFrames.Any(f => f.Opcode == WorldOpcodes.ZoneNpcMoveToNotifyS2C), "Chasing NPC must emit 0x12347A53 smooth move packets");

            // Regression check: NPC melee attack cadence must enforce wind-up + post-swing recovery (>= 2200ms), never rapid-firing every tick.
            session.X = mob.X + 150.0f;
            session.Y = mob.Y;
            session.Z = mob.Z;
            mob.AiState = NpcAiState.Attack;
            mob.NextAttackUtc = t;
            int npcAttackCastCount = 0;
            bool sawAtomicHitAndHpBatch = false;
            for (int tick = 0; tick < 16; tick++) // 4.0 seconds total (16 x 250ms)
            {
                t = t.AddMilliseconds(250);
                InvokeStepTutorialNpcAi(sim, session, outbound.Writer, t);
                List<RawPacketFrame> rawTickFrames = [];
                while (outbound.Reader.TryRead(out RawPacketFrame rf))
                {
                    rawTickFrames.Add(rf);
                }

                foreach (RawPacketFrame rf in rawTickFrames)
                {
                    if (rf.Opcode == WorldOpcodes.Lz4BatchS2C)
                    {
                        IReadOnlyList<RawPacketFrame> batchSub = PcapNgWorldStreamReader.UnpackOutboundFrames([rf]);
                        if (batchSub.Any(s => s.Opcode == WorldOpcodes.ZoneSkillHitEffectNotifyS2C) &&
                            batchSub.Any(s => s.Opcode == WorldOpcodes.ZonePlayerStatsUpdateS2C))
                        {
                            sawAtomicHitAndHpBatch = true;
                        }
                    }
                }

                IReadOnlyList<RawPacketFrame> tickFrames = PcapNgWorldStreamReader.UnpackOutboundFrames(rawTickFrames);
                npcAttackCastCount += tickFrames.Count(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C);
            }

            Assert(npcAttackCastCount is >= 1 and <= 2,
                $"NPC attack cadence over 4.0s must be 1-2 swings with post-swing recovery (got {npcAttackCastCount})");
            Assert(sawAtomicHitAndHpBatch,
                "NPC hit impact must flush 0x12344A7F damage and 0x12346E77 player HP update atomically in the same LZ4 batch");

            // Regression check: Precision Dash off-map wall clamping via FloorElevationGrid (<= 150cm from walkable node)
            bool dashedOffMap = grid.TryClampDashPath(20202u, -856133.625f, 630478.1875f, -51117.0f, -999999.0f, 999999.0f, 150.0f,
                out float clampedX, out float clampedY, out _);
            Assert(!dashedOffMap || MathF.Sqrt(((clampedX - (-856133.625f)) * (clampedX - (-856133.625f))) + ((clampedY - 630478.1875f) * (clampedY - 630478.1875f))) < 5000.0f,
                "FloorElevationGrid.TryClampDashPath must stop Precision Dash before leaving walkable cave floor nodes");

            // Regression check: Corridor Z-gating (|npc.Z - player.Z| > 250cm must deal 0 phantom damage)
            int hpBeforeZTest = session.CurrentHp;
            session.Z = mob.Z + 400.0f;
            mob.PendingHitAtUtc = t;
            mob.NextAttackUtc = t;
            t = t.AddMilliseconds(250);
            InvokeStepTutorialNpcAi(sim, session, outbound.Writer, t);
            Assert(session.CurrentHp == hpBeforeZTest,
                $"Monster >250cm vertically away must deal 0 phantom damage (HP {hpBeforeZTest} -> {session.CurrentHp})");
        });

        await RunTestAsync("4. Tutorial Props, Grapple Hook & Shift Dash Morph (Low-Profile Capsule)", async () =>
        {
            (WorldPacketRouter router, _, WorldSessionState session, Channel<RawPacketFrame> outbound, _) =
                await CreateEnteredTutorialSessionAsync();

            // Grapple hook (0x12344443 -> 0x12344444)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneGrappleCastC2S, new byte[4]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> grappleFrames = DrainUnpacked(outbound);
            Assert(grappleFrames.Any(f => f.Opcode == WorldOpcodes.ZoneGrappleCastAckS2C), "Grapple must emit 0x12344444 ack");

            // Shift Dash Morph activate (0x1234444F -> 0x12344440 + 0x12346FD7 + 0x12346F36 morph_id=1000202)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMorphActivateC2S, new byte[4]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> morphOn = DrainUnpacked(outbound);
            Assert(session.IsMorphed && session.ActiveMorphId == 1000202u, "Shift must set IsMorphed=true and ActiveMorphId=1000202u");
            Assert(morphOn.Any(f => f.Opcode == WorldOpcodes.ZoneMorphActivateAckS2C), "Must emit 0x12344440");
            Assert(morphOn.Any(f => f.Opcode == WorldOpcodes.ZoneMorphTransformNotifyS2C &&
                                    ZoneMorphTransformNotify.Parser.ParseFrom(f.Payload.Span).MorphId == 1000202u),
                "Must emit 0x12346F36 with MorphId=1000202u");

            // Cancel Dash Morph (0x12344441 -> 0x12346F36 morph_id=2)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMorphCancelC2S, new byte[4]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> morphOff = DrainUnpacked(outbound);
            Assert(!session.IsMorphed, "Cancel morph must clear IsMorphed=false");
            Assert(morphOff.Any(f => f.Opcode == WorldOpcodes.ZoneMorphTransformNotifyS2C &&
                                     ZoneMorphTransformNotify.Parser.ParseFrom(f.Payload.Span).MorphId == 2u),
                "Cancel morph must emit 0x12346F36 with MorphId=2u");
        });

        await RunTestAsync("5. Final Boss HP Floor (24/2600 ~1%), SNR_FI_CS_20_MeetYan & 20202->20212 Teleport", async () =>
        {
            (WorldPacketRouter router, WorldSimulationEngine sim, WorldSessionState session, Channel<RawPacketFrame> outbound, InMemoryCharacterRepository charRepo) =
                await CreateEnteredTutorialSessionAsync();

            NpcRuntimeState boss = session.SpawnedNpcs.Values.FirstOrDefault(n => n.NpcTemplateId == 2020016)
                ?? session.DeferredTutorialNpcs.Values.First(n => n.NpcTemplateId == 2020016);
            session.DeferredTutorialNpcs.Remove(boss.EntityId);
            session.SpawnedNpcs[boss.EntityId] = boss;
            boss.CurrentHp = 150;
            boss.MaxHp = 2600;
            boss.IsAggroed = true;
            session.CurrentTargetEntityId = boss.EntityId;
            session.PendingPlayerHits.Add(new PendingPlayerSkillImpact
            {
                ExecSyncDueAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(-20),
                TargetEntityId = boss.EntityId,
                DueAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(-10),
                CastSequence = 200,
                ActionSlot3 = 100,
                SkillHash = 1912351328u,
                EffectId = 1910778464u,
                RawDamage = 999,
                HitTimeMs = 150,
                ReactionFlags = 1,
                CooldownFeatureId = 0,
                IsFinalHitOfCast = true
            });

            InvokeStepPendingPlayerHits(sim, session, outbound.Writer, DateTimeOffset.UtcNow);
            IReadOnlyList<RawPacketFrame> bossFrames = DrainUnpacked(outbound);

            Assert(boss.CurrentHp == 26 || boss.CurrentHp == 24, $"Boss HP must clamp at floor (~1%, got {boss.CurrentHp})");
            Assert(!bossFrames.Any(f => f.Opcode == WorldOpcodes.ZoneNpcDeathStateNotifyS2C), "Tutorial boss must NEVER emit death packet 0x12346F6D");
            Assert(session.ActiveCutsceneName == "SNR_FI_CS_20_MeetYan", $"Expected SNR_FI_CS_20_MeetYan, got '{session.ActiveCutsceneName}'");
            Assert(bossFrames.Any(f => f.Opcode == WorldOpcodes.ZoneCutsceneStartNotifyS2C &&
                                       ZoneCutsceneStartNotify.Parser.ParseFrom(f.Payload.Span).Body?.CutsceneName == "SNR_FI_CS_20_MeetYan"),
                "Boss threshold must emit 0x12346F9E SNR_FI_CS_20_MeetYan");
            Assert(bossFrames.Any(f => f.Opcode == WorldOpcodes.ZoneCameraTriggerNotifyS2C &&
                                       ZoneCameraTriggerNotify.Parser.ParseFrom(f.Payload.Span).TriggerName == "Cam_Trigger_Codex0_008_A"),
                "Boss threshold must emit Cam_Trigger_Codex0_008_A");

            // Client finishes/skips SNR_FI_CS_20_MeetYan (C2S 0x12346F6A) -> persists & teleports to 20212
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneCutsceneFinishC2S, new byte[24]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> tpFrames = DrainUnpacked(outbound);
            Assert(session.ZoneId == 20212u, $"Expected ZoneId=20212 after boss cutscene, got {session.ZoneId}");
            Assert(charRepo.SavedPositions.Any(p => p.ZoneId == 20212 && MathF.Abs(p.X - (-881360.25f)) < 1.0f),
                "Must persist open-world 20212 destination (-881360.25, 617221.8125, -43119.6172) to PostgreSQL");
            RawPacketFrame? mapEnterFrame = tpFrames.LastOrDefault(f => f.Opcode == WorldOpcodes.ZoneMapEnterNotifyS2C);
            Assert(mapEnterFrame is not null, "Must emit 0x12347A7D teleport to 20212");
            ZoneMapEnterNotify mapEnter = ZoneMapEnterNotify.Parser.ParseFrom(mapEnterFrame!.Value.Payload.Span);
            Assert(mapEnter.ZoneId == 20212u && mapEnter.Heading == 109590u,
                $"Expected 0x12347A7D ZoneId=20212 Heading=109590, got ZoneId={mapEnter.ZoneId} Heading={mapEnter.Heading}");
        });

        await RunTestAsync("6. Retail PCAP AttackSpeed Stat Encoding, LMB Combo-Chain & Animation Lock Parity", async () =>
        {
            RequireFixture(pcapPath);
            // 1. Compare emitted 0x12347F79 #47 AttackSpeed/ActionSpeed/MoveSpeed stats directly against retail 231357.pcapng
            IReadOnlyList<CapturedWorldFrame> retailFrames = PcapNgWorldStreamReader.ReadPort11000Frames(pcapPath);
            CapturedWorldFrame retailEnterFrame = retailFrames.First(f => f.Direction == PacketDirection.S2C && f.Opcode == WorldOpcodes.ZonePlayerLoadResponseS2C);
            ZonePlayerLoadResponse retailEnter = ZonePlayerLoadResponse.Parser.ParseFrom(retailEnterFrame.Payload);
            ZoneStatEntry retailAtkSpeed = retailEnter.Stats.Entries.First(e => e.StatId == 10);
            ZoneStatEntry retailWeaponRating = retailEnter.Stats.Entries.First(e => e.StatId == 12);
            ZoneStatEntry retailMoveSpeed = retailEnter.Stats.Entries.First(e => e.StatId == 282);

            var charRepo = new InMemoryCharacterRepository();
            var gameData = new InMemoryGameDataRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, gameData);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11000);
            byte[] enterReq = new ZoneEnterRequest
            {
                SessionLabel = "Vaelor",
                Ticket = new GateWorldTransferTicket { TransferTicket = "test-ticket" }
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> enterFrames = DrainUnpacked(outbound);
            RawPacketFrame localEnterFrame = enterFrames.First(f => f.Opcode == WorldOpcodes.ZonePlayerLoadResponseS2C);
            ZonePlayerLoadResponse localEnter = ZonePlayerLoadResponse.Parser.ParseFrom(localEnterFrame.Payload.Span);
            ZoneStatEntry localAtkSpeed = localEnter.Stats.Entries.First(e => e.StatId == 10);
            ZoneStatEntry localWeaponRating = localEnter.Stats.Entries.First(e => e.StatId == 12);
            ZoneStatEntry localMoveSpeed = localEnter.Stats.Entries.First(e => e.StatId == 282);

            Assert(localAtkSpeed.TotalValue == retailAtkSpeed.TotalValue && localAtkSpeed.BonusA == retailAtkSpeed.BonusA,
                $"AttackSpeed StatId=10 mismatch: local=({localAtkSpeed.BonusA}/{localAtkSpeed.TotalValue}), retail=({retailAtkSpeed.BonusA}/{retailAtkSpeed.TotalValue})");
            Assert(localWeaponRating.TotalValue == retailWeaponRating.TotalValue,
                $"AttackSpeed rating StatId=12 mismatch: local={localWeaponRating.TotalValue}, retail={retailWeaponRating.TotalValue}");
            Assert(localMoveSpeed.TotalValue == retailMoveSpeed.TotalValue,
                $"MoveSpeed StatId=282 mismatch: local={localMoveSpeed.TotalValue}, retail={retailMoveSpeed.TotalValue}");

            // 2. Verify sequential Greatsword LMB combo chain (0 -> 1 -> 2 -> 3 -> 0) and strict animation lock
            (WorldPacketRouter combatRouter, WorldSimulationEngine sim, WorldSessionState combatSession, Channel<RawPacketFrame> combatOut, _) =
                await CreateEnteredTutorialSessionAsync();
            NpcRuntimeState mob = combatSession.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2020018);
            combatSession.X = mob.X - 180.0f;
            combatSession.Y = mob.Y;
            combatSession.Z = mob.Z;
            combatSession.HasPlaintextPosition = true;
            combatSession.CurrentTargetEntityId = mob.EntityId;
            mob.MaxHp = 50000;
            mob.CurrentHp = 50000;

            uint[] expectedCombo = [1895908316u, 1896825994u, 1896694938u, 1897088176u, 1895908316u];
            for (int step = 0; step < expectedCombo.Length; step++)
            {
                await combatRouter.HandleFrameAsync(combatSession, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, BasicCastPayload(expectedCombo[step])), combatOut.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> castFrames = DrainUnpacked(combatOut);
                RawPacketFrame? castStartFrame = castFrames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C);
                Assert(castStartFrame is not null, $"LMB combo step {step} must emit 0x12344474");
                ZoneEntityCombatStateNotify castStart = ZoneEntityCombatStateNotify.Parser.ParseFrom(castStartFrame!.Value.Payload.Span);
                Assert(castStart.StateHash == expectedCombo[step], $"Combo step {step}: expected 0x{expectedCombo[step]:X8}, got 0x{castStart.StateHash:X8}");
                Assert(castStart.TimerB == retailAtkSpeed.TotalValue, $"0x12344474 TimerB ({castStart.TimerB}) must match retail StatId=10 ({retailAtkSpeed.TotalValue})");
                Assert(castStart.AliveFlag == 0, "Normal LMB cast must have AliveFlag=0");

                // Rapid spam click immediately during active animation lock must be ignored (no new 0x12344474 and no premature 0x1234444A cancel)
                await combatRouter.HandleFrameAsync(combatSession, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, BasicCastPayload(expectedCombo[step])), combatOut.Writer, CancellationToken.None);
                await combatRouter.HandleFrameAsync(combatSession, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(1897769536u, 1912351328u)), combatOut.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> spamFrames = DrainUnpacked(combatOut);
                Assert(spamFrames.Count == 0, $"Spam clicks during active animation lock must emit 0 frames (got {spamFrames.Count})");

                // Advance into the 200ms input-buffer tail at the end of the swing
                combatSession.ActionLockUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(WorldPacketRouter.ActionLockInputBufferMs - 50);
            }

            // 3. Verify idle pause (> ComboResetIdleMs) resets ComboIndex back to 0 (1895908316)
            combatSession.ActionLockUntilUtc = DateTimeOffset.MinValue;
            combatSession.LastAutoAttackUtc = DateTimeOffset.UtcNow.AddMilliseconds(-(WorldPacketRouter.ComboResetIdleMs + 200));
            await combatRouter.HandleFrameAsync(combatSession, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, BasicCastPayload()), combatOut.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> resetFrames = DrainUnpacked(combatOut);
            ZoneEntityCombatStateNotify resetCast = ZoneEntityCombatStateNotify.Parser.ParseFrom(
                resetFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C).Payload.Span);
            Assert(resetCast.StateHash == 1895908316u, $"Idle combo reset must restart at Hit 0 (1895908316u), got {resetCast.StateHash}");

            // 4. Verify skill-end (0x1234444A) only fires once simulation reaches PendingCastEndAtUtc
            InvokeStepPendingPlayerHits(sim, combatSession, combatOut.Writer, DateTimeOffset.UtcNow.AddMilliseconds(300));
            Assert(!DrainUnpacked(combatOut).Any(f => f.Opcode == WorldOpcodes.ZoneSkillCastEndNotifyS2C),
                "0x1234444A skill-end must NOT fire before animation duration completes");
            InvokeStepPendingPlayerHits(sim, combatSession, combatOut.Writer, DateTimeOffset.UtcNow.AddMilliseconds(1200));
            Assert(DrainUnpacked(combatOut).Any(f => f.Opcode == WorldOpcodes.ZoneSkillCastEndNotifyS2C),
                "0x1234444A skill-end must fire once PendingCastEndAtUtc expires");
        });

        await RunTestAsync("7. Tutorial Entry WASD Unlock, No-Snapback Move & 0x12346878 LMB Slot Ordering", async () =>
        {
            var charRepo = new InMemoryCharacterRepository();
            var gameData = new InMemoryGameDataRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, gameData);
            var session = new WorldSessionState(Guid.NewGuid(), 11000);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            byte[] enterReq = new ZoneEnterRequest
            {
                SessionLabel = "Vaelor",
                Ticket = new GateWorldTransferTicket { TransferTicket = "test-ticket" }
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);

            // 1. Intro cutscene finish must immediately unlock WASD (2_Tutorial_FI_Move_00 + InputControl #2=1 + PlayerUnlockPos)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneCutsceneFinishC2S, new byte[24]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> unlockFrames = DrainUnpacked(outbound);
            Assert(unlockFrames.Any(f => f.Opcode == WorldOpcodes.ZonePlayerUnlockPosNotifyS2C),
                "Tutorial entry must emit 0x12347A3B ZonePlayerUnlockPosNotifyS2C");
            Assert(unlockFrames.Any(f => f.Opcode == WorldOpcodes.ZoneInputControlNotifyS2C &&
                                         ZoneInputControlNotify.Parser.ParseFrom(f.Payload.Span).UnknownField2 == 1),
                "Tutorial entry must emit 0x12346F66 ZoneInputControlNotify { UnknownField2 = 1 }");
            Assert(unlockFrames.Any(f => f.Opcode == WorldOpcodes.ZoneTutorialStepNotifyS2C &&
                                         ZoneTutorialStepNotify.Parser.ParseFrom(f.Payload.Span).StepName == "2_Tutorial_FI_Move_00"),
                "Tutorial entry must emit 2_Tutorial_FI_Move_00 so UE4 unlocks WASD immediately");

            // 2. C2S MoveSync must update Vaelor's (X, Y, Z, Heading) cleanly with 0 rubber-band/snap-back echo packets
            float newX = session.X + 240.0f;
            float newY = session.Y + 120.0f;
            float newZ = session.Z;
            uint newHeading = 42000u;
            byte[] moveBytes = new ZoneMoveSyncBroadcast
            {
                EntityId = session.EntityId,
                State = new ZoneMoveState
                {
                    Position = new WorldVector3 { X = newX, Y = newY, Z = newZ },
                    Heading = newHeading
                }
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMoveSyncC2S, moveBytes), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> moveReplies = DrainUnpacked(outbound);
            Assert(moveReplies.Count == 0, $"Normal WASD move must not echo snap-back packets (got {moveReplies.Count})");
            Assert(MathF.Abs(session.X - newX) < 0.01f && MathF.Abs(session.Y - newY) < 0.01f && session.Heading == newHeading,
                $"MoveSync must update Vaelor's transform to ({newX}, {newY}, {newZ}, {newHeading})");

            // 3. 0x12346878 SkillSet bar must place primary kPrimeSkill (1897506892u, UnknownField3=1) at LMB index 0
            RawPacketFrame skillBarFrame = unlockFrames.First(f => f.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C);
            ZoneActiveSkillBarNotify skillBar = ZoneActiveSkillBarNotify.Parser.ParseFrom(skillBarFrame.Payload.Span);
            Assert(skillBar.Entries.Count >= 2, "0x12346878 must contain active hotbar entries");
            Assert(skillBar.Entries[0].SkillId == 1897506892u && skillBar.Entries[0].UnknownField3 == 1,
                $"LMB slot (index 0) must be Greatsword kPrimeSkill 1897506892u (UnknownField3=1), got {skillBar.Entries[0].SkillId} (f3={skillBar.Entries[0].UnknownField3})");
            Assert(skillBar.Entries[1].SkillId == 1897769536u,
                $"Slot index 1 (kButton01) must be 1897769536u, got {skillBar.Entries[1].SkillId}");

            // 4. Clicking LMB (54B 0x12344473) must execute 0-MP Greatsword LMB combo (1895908316 -> 1896825994) with 0 cooldown sweeps
            NpcRuntimeState mob = session.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2020018);
            session.X = mob.X - 180.0f;
            session.Y = mob.Y;
            session.Z = mob.Z;
            session.CurrentTargetEntityId = mob.EntityId;
            int mpBefore = session.CurrentMp;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, BasicCastPayload()), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> lmb54Frames = DrainUnpacked(outbound);
            ZoneEntityCombatStateNotify lmb54Cast = ZoneEntityCombatStateNotify.Parser.ParseFrom(
                lmb54Frames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C).Payload.Span);
            Assert(lmb54Cast.StateHash == 1895908316u, $"54B LMB click must execute Hit 0 (1895908316u), got {lmb54Cast.StateHash}");
            Assert(session.CurrentMp == mpBefore, "54B LMB basic attack must cost 0 MP");
            Assert(!lmb54Frames.Any(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C),
                "54B LMB basic attack must never emit 0x12346F72 hotbar cooldown sweeps");

            // 5. Weapon swap (Y) when Stage >= 2 must flip LMB slot (index 0) to Secondary kPrimeSkill (1895118858u)
            session.TutorialStage = 2;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneWeaponSwapRequestC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> swapFrames = DrainUnpacked(outbound);
            ZoneActiveSkillBarNotify swapBar = ZoneActiveSkillBarNotify.Parser.ParseFrom(
                swapFrames.First(f => f.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C).Payload.Span);
            Assert(swapBar.Entries[0].SkillId == 1895118858u && swapBar.Entries[0].UnknownField3 == 1,
                $"After Y swap, LMB slot (index 0) must be Secondary kPrimeSkill 1895118858u, got {swapBar.Entries[0].SkillId}");
        });

        await RunTestAsync("8. Embedded tools/data/*.json FrozenDictionary & Skill-Timing Linkage", async () =>
        {
            var jsonRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(
                devDataOverrideDir: null,
                isDevelopment: false,
                infoLogger: msg => Console.WriteLine($"   {msg}"));
            LibertyCore.Shared.Persistence.WorldTemplateCatalog catalog =
                await jsonRepo.LoadWorldCatalogAsync(CancellationToken.None);

            Assert(!catalog.LoadedFromPostgres, "EmbeddedJsonCatalogLoader must load from embedded LibertyCore.Data.*.json (not PostgreSQL)");
            Assert(catalog.LocalizationStringCount == 0, "localization.json must remain on disk (not loaded into World RAM)");
            Assert(catalog.Skills.Count >= 17000, $"Expected >=17000 skills from skills.json, got {catalog.Skills.Count}");
            Assert(catalog.SkillEffects is { Count: >= 17000 }, $"Expected >=17000 skill effects, got {catalog.SkillEffects?.Count ?? 0}");
            Assert(catalog.SkillSets is { Count: >= 1000 }, $"Expected >=1000 SkillSet steps, got {catalog.SkillSets?.Count ?? 0}");
            Assert(catalog.SkillSetCombos is { Count: >= 900 }, $"Expected >=900 SkillSet combos, got {catalog.SkillSetCombos?.Count ?? 0}");
            Assert(catalog.Items.Count >= 4000, $"Expected >=4000 items from items.json, got {catalog.Items.Count}");
            Assert(catalog.Npcs.Count >= 400, $"Expected >=400 NPCs from npcs.json, got {catalog.Npcs.Count}");
            Assert(catalog.Quests.Count >= 4000, $"Expected >=4000 quests from quests.json, got {catalog.Quests.Count}");
            Assert(catalog.Shops is { Count: > 0 }, $"Expected >0 shops from shops.json, got {catalog.Shops?.Count ?? 0}");
            Assert(catalog.Loot is { Count: > 0 }, $"Expected >0 loot entries from loot.json, got {catalog.Loot?.Count ?? 0}");
            Assert(catalog.Morphs is { Count: > 0 } && catalog.Morphs.ContainsKey(1000202), $"Expected morph 1000202 in morphs.json, got {catalog.Morphs?.Count ?? 0}");
            Assert(catalog.Zones is { Count: > 0 } && catalog.Zones.ContainsKey(20202) && catalog.Zones.ContainsKey(20212), $"Expected zones 20202/20212 in zones.json, got {catalog.Zones?.Count ?? 0}");
            Assert(catalog.WorldObjects is { Count: > 0 }, $"Expected >0 world objects from world_objects.json, got {catalog.WorldObjects?.Count ?? 0}");
            Assert(catalog.Abnormals is { Count: >= 3000 }, $"Expected >=3000 abnormals from abnormals.json, got {catalog.Abnormals?.Count ?? 0}");
            Assert(catalog.Crafts is { Count: >= 700 }, $"Expected >=700 crafts from crafts.json, got {catalog.Crafts?.Count ?? 0}");
            Assert(catalog.Achievements is { Count: >= 1500 }, $"Expected >=1500 achievements from achievements.json, got {catalog.Achievements?.Count ?? 0}");
            Assert(catalog.Teleports is { Count: >= 300 }, $"Expected >=300 teleports from teleports.json, got {catalog.Teleports?.Count ?? 0}");
            Assert(catalog.Levels is { Count: >= 50 } && catalog.Levels.ContainsKey(1), $"Expected >=50 levels from levels.json, got {catalog.Levels?.Count ?? 0}");
            Assert(catalog.Social is { Count: >= 200 }, $"Expected >=200 social entries from social.json, got {catalog.Social?.Count ?? 0}");
            var embeddedNavGrid = FloorElevationGrid.LoadFromCatalogOrDisk(jsonRepo);
            Assert(embeddedNavGrid.TotalCellCount > 0, $"Expected >0 floor cells from embedded nav_zone_20212.json, got {embeddedNavGrid.TotalCellCount}");
            Assert(catalog.StaticNpcSpawns.Count >= 39, $"Expected >=39 NPC spawns from world_npcs.json, got {catalog.StaticNpcSpawns.Count}");
            Assert(catalog.SafePoints.Count >= 2, $"Expected >=2 safe points from world_npcs.json, got {catalog.SafePoints.Count}");
            Assert(catalog.TutorialConditionBlueprints is { Count: >= 6 } &&
                   catalog.TutorialConditionBlueprints.ContainsKey("Tutorial_Master01") &&
                   catalog.TutorialConditionBlueprints.ContainsKey("Tutorial_Onboard"),
                $"Expected all 6 TutorialCondition Blueprints loaded, got {catalog.TutorialConditionBlueprints?.Count ?? 0}");
            Assert(catalog.TutorialSteps is { Count: >= 29 } &&
                   catalog.TutorialSteps.TryGetValue("1_Tutorial_FI_Combat_00", out var combatStep) &&
                   combatStep.ConditionBlueprintName == "Tutorial_Master01" &&
                   combatStep.ConditionEventCount > 0 &&
                   catalog.TutorialSteps.TryGetValue("2_Tutorial_FI_Move_00", out var moveStep) &&
                   moveStep.ConditionBlueprintName == "Tutorial_Master01" &&
                   catalog.TutorialSteps.TryGetValue("45_Tutorial_FI_WeaponSwap_00", out var swapStep) &&
                   swapStep.ConditionBlueprintName == "Tutorial_Master01",
                "Expected opening tutorial steps (1_Tutorial_FI_Combat_00, 2_Tutorial_FI_Move_00, 45_Tutorial_FI_WeaponSwap_00) linked to TutorialCondition/Tutorial_Master01");

            // Verify Gate 1 Greatsword combo & active skills resolve with CatalogHit=true and exact ms timings from server_data/*.json
            var testSession = new WorldSessionState(Guid.NewGuid(), 11000) { MaxMp = 450, CurrentMp = 450 };
            ResolvedSkillExecution hit0 = SkillExecutionEngine.Resolve(testSession, jsonRepo, 1895908316u, 1897506892u, 0, 0, 350, 860, 0);
            ResolvedSkillExecution hit1 = SkillExecutionEngine.Resolve(testSession, jsonRepo, 1896825994u, 1897506892u, 0, 0, 350, 990, 0);
            ResolvedSkillExecution hit2 = SkillExecutionEngine.Resolve(testSession, jsonRepo, 1896694938u, 1897506892u, 0, 0, 350, 840, 0);
            ResolvedSkillExecution hit3 = SkillExecutionEngine.Resolve(testSession, jsonRepo, 1897088176u, 1897506892u, 0, 0, 350, 870, 0);
            ResolvedSkillExecution valiant = SkillExecutionEngine.Resolve(testSession, jsonRepo, 1912351328u, 1897769536u, 90, 0, 350, 12000, 0);
            ResolvedSkillExecution dash = SkillExecutionEngine.Resolve(testSession, jsonRepo, 1911937964u, 1898294348u, 110, 0, 1050, 18000, 0);

            Assert(hit0.CatalogHit && hit0.TimerAMs is >= 1398 and <= 1401 && hit0.HitTimeMs is >= 518 and <= 522 && hit0.HitFrameMs > 0,
                $"Hit0 (1895908316) expected CatalogHit=true, TimerAMs~1400, HitTimeMs~520, got Hit={hit0.CatalogHit} TimerA={hit0.TimerAMs} HitTime={hit0.HitTimeMs} HitFrame={hit0.HitFrameMs}");
            Assert(hit1.CatalogHit && hit1.HitTimeMs is >= 438 and <= 441 && hit1.HitFrameMs > 0,
                $"Hit1 (1896825994) expected CatalogHit=true, HitTimeMs~440, got Hit={hit1.CatalogHit} HitTime={hit1.HitTimeMs} HitFrame={hit1.HitFrameMs}");
            Assert(hit2.CatalogHit && hit2.TimerAMs > 0 && hit2.HitFrameMs > 0,
                $"Hit2 (1896694938) expected CatalogHit=true, got Hit={hit2.CatalogHit} TimerA={hit2.TimerAMs} HitFrame={hit2.HitFrameMs}");
            Assert(hit3.CatalogHit && hit3.TimerAMs > 0 && hit3.HitFrameMs > 0,
                $"Hit3 (1897088176) expected CatalogHit=true, got Hit={hit3.CatalogHit} TimerA={hit3.TimerAMs} HitFrame={hit3.HitFrameMs}");
            Assert(valiant.CatalogHit && valiant.TimerAMs > 0,
                $"Valiant Brawl (1912351328) expected CatalogHit=true, got Hit={valiant.CatalogHit} TimerA={valiant.TimerAMs}");
            Assert(dash.CatalogHit && dash.IsDash && dash.DashDistanceCm >= 1050,
                $"Precision Dash (1911937964) expected CatalogHit=true & IsDash, got Hit={dash.CatalogHit} Dash={dash.DashDistanceCm}");

            Console.WriteLine($"   EmbeddedJsonCatalogLoader boot ({jsonRepo.ActiveSourceMode}): {jsonRepo.LastLoadElapsedMs}ms | Skills={catalog.Skills.Count}, Effects={catalog.SkillEffects!.Count}, Sets={catalog.SkillSets!.Count}, Combos={catalog.SkillSetCombos!.Count}, Items={catalog.Items.Count}, Npcs={catalog.Npcs.Count}, Quests={catalog.Quests.Count}, Spawns={catalog.StaticNpcSpawns.Count}");
            Console.WriteLine($"   Gate 1 GS Hit0 (0x{1895908316u:X8}): Source={hit0.TimingSource} CastMs={hit0.CastTimeMs} HitFrameMs={hit0.HitFrameMs} TimerA={hit0.TimerAMs} HitTimeMs={hit0.HitTimeMs}");
            Console.WriteLine($"   Gate 1 GS Hit1 (0x{1896825994u:X8}): Source={hit1.TimingSource} CastMs={hit1.CastTimeMs} HitFrameMs={hit1.HitFrameMs} TimerA={hit1.TimerAMs} HitTimeMs={hit1.HitTimeMs}");
            Console.WriteLine($"   Gate 1 GS Hit2 (0x{1896694938u:X8}): Source={hit2.TimingSource} CastMs={hit2.CastTimeMs} HitFrameMs={hit2.HitFrameMs} TimerA={hit2.TimerAMs} HitTimeMs={hit2.HitTimeMs}");
            Console.WriteLine($"   Gate 1 GS Hit3 (0x{1897088176u:X8}): Source={hit3.TimingSource} CastMs={hit3.CastTimeMs} HitFrameMs={hit3.HitFrameMs} TimerA={hit3.TimerAMs} HitTimeMs={hit3.HitTimeMs}");
            Console.WriteLine($"   Gate 1 Valiant (0x{1912351328u:X8}): Source={valiant.TimingSource} CastMs={valiant.CastTimeMs} HitFrameMs={valiant.HitFrameMs} TimerA={valiant.TimerAMs} HitTimeMs={valiant.HitTimeMs}");
            Console.WriteLine($"   Gate 1 Dash    (0x{1911937964u:X8}): Source={dash.TimingSource} CastMs={dash.CastTimeMs} HitFrameMs={dash.HitFrameMs} TimerA={dash.TimerAMs} HitTimeMs={dash.HitTimeMs}");

            // Verify WorldPacketRouter wired with JsonGameDataRepository spawns DT_NpcSpawns.json & emits TLSkill.json TimerA in 0x12344474
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, jsonRepo);
            var session = new WorldSessionState(Guid.NewGuid(), 11000);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            byte[] enterReq = new ZoneEnterRequest
            {
                SessionLabel = "Vaelor",
                Ticket = new GateWorldTransferTicket { TransferTicket = "json-test" }
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneCutsceneFinishC2S, new byte[24]), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);

            Assert(session.SpawnedNpcs.Count + session.DeferredTutorialNpcs.Count >= 20,
                $"WorldPacketRouter must load Zone 20202 NPCs from world_npcs.json (spawned={session.SpawnedNpcs.Count}, deferred={session.DeferredTutorialNpcs.Count})");
            Assert(!session.SpawnedNpcs.Values.Any(n => n.NpcTemplateId == 2020020) &&
                   session.DeferredTutorialNpcs.Values.Any(n => n.NpcTemplateId == 2020020),
                "Room 2 tutorial boss (2020020) must be deferred on initial spawn until approached (matching 110200.pcapng [465])");
            NpcRuntimeState mob = session.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2020018);
            session.X = mob.X - 180.0f;
            session.Y = mob.Y;
            session.Z = mob.Z;
            session.HasPlaintextPosition = true;
            session.CurrentTargetEntityId = mob.EntityId;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, BasicCastPayload()), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> castFrames = DrainUnpacked(outbound);
            ZoneEntityCombatStateNotify castStart = ZoneEntityCombatStateNotify.Parser.ParseFrom(
                castFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C).Payload.Span);
            Assert(castStart.StateHash == 1895908316u && castStart.TimerA is >= 1398 and <= 1401,
                $"0x12344474 must carry TLSkill.json TimerA (~1400), got Skill={castStart.StateHash} TimerA={castStart.TimerA}");
        });

        await RunTestAsync("9. Retail world_spawns.json FrozenDictionary Load, Patrol Waypoints & 0x12347A53 Move Emission", async () =>
        {
            var jsonRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            LibertyCore.Shared.Persistence.WorldTemplateCatalog catalog =
                await jsonRepo.LoadWorldCatalogAsync(CancellationToken.None);

            Assert(catalog.NpcSpawnsByEntity is { Count: >= 39 },
                $"Expected >=39 retail spawns in FrozenDictionary from data/server_data/spawns_20212.json, got {catalog.NpcSpawnsByEntity?.Count ?? 0}");
            Assert(catalog.NpcSpawnsByEntity!.TryGetValue(26420702UL, out var gate1Mob) &&
                   gate1Mob.NpcTemplateId == 2020018 &&
                   MathF.Abs(gate1Mob.X - (-856244.625f)) < 1.0f &&
                   gate1Mob.Yaw == 101580u,
                "Gate 1 mob 26420702 (2020018) must match exact retail PCAP (X, Y, Z, Yaw)");
            Assert(catalog.NpcSpawnsByEntity.TryGetValue(20492610UL, out var gate2Mob) &&
                   gate2Mob.NpcTemplateId == 2020020 &&
                   gate2Mob.PatrolWaypoints.Count >= 5 &&
                   gate2Mob.WalkSpeed >= 200f &&
                   gate2Mob.RunSpeed >= 400f,
                "Gate 2 mob 20492610 (2020020) must carry extracted retail patrol waypoints and walk/run speeds");

            // Step NpcAiAndPhysicsEngine while player is far away -> Gate 2 mob patrols waypoints and emits 0x12347A53
            var floorGrid = FloorElevationGrid.LoadFromDisk(floorGridPath);
            var aiEngine = new LibertyCore.World.Handlers.NpcAiAndPhysicsEngine(jsonRepo);
            var session = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                ZoneId = 20202,
                X = -856133.625f,
                Y = 630478.1875f,
                Z = -51117.01f,
                HasPlaintextPosition = true,
                ActiveCutsceneName = string.Empty
            };
            var patrolNpc = new NpcRuntimeState
            {
                EntityId = gate2Mob!.EntityId,
                NpcTemplateId = gate2Mob.NpcTemplateId,
                MaxHp = gate2Mob.MaxHp,
                CurrentHp = gate2Mob.MaxHp,
                Level = gate2Mob.Level,
                IsHostile = true,
                WalkSpeed = gate2Mob.WalkSpeed,
                RunSpeed = gate2Mob.RunSpeed,
                MoveSpeed = gate2Mob.RunSpeed,
                PatrolWaypoints = gate2Mob.PatrolWaypoints,
                PatrolWaypointIndex = 1,
                HomeX = gate2Mob.X,
                HomeY = gate2Mob.Y,
                HomeZ = gate2Mob.Z,
                HomeHeading = gate2Mob.Yaw,
                X = gate2Mob.X,
                Y = gate2Mob.Y,
                Z = gate2Mob.Z,
                Heading = gate2Mob.Yaw
            };
            session.SpawnedNpcs[patrolNpc.EntityId] = patrolNpc;

            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            float startX = patrolNpc.X;
            float startY = patrolNpc.Y;
            DateTimeOffset simNow = DateTimeOffset.UtcNow;
            int totalMovePackets = 0;
            for (int tick = 0; tick < 20; tick++)
            {
                simNow = simNow.AddMilliseconds(300);
                aiEngine.StepTutorialNpcAi(session, floorGrid, outbound.Writer, simNow);
                IReadOnlyList<RawPacketFrame> emitted = DrainUnpacked(outbound);
                totalMovePackets += emitted.Count(f => f.Opcode == WorldOpcodes.ZoneMoveSyncS2C);
            }

            Assert(totalMovePackets > 0, "Idle patrol NPC must emit [S2C] 0x12347A78 ZoneMoveSyncS2C packets");
            Assert(MathF.Abs(patrolNpc.X - startX) > 10f || MathF.Abs(patrolNpc.Y - startY) > 10f,
                "Patrol NPC position must advance smoothly along extracted retail waypoints");
        });

        await RunTestAsync("10. Post-First-Boss-Kill Cast Clear, TutorialDirector Unlock & WASD Move Parity", async () =>
        {
            (WorldPacketRouter router, WorldSimulationEngine sim, WorldSessionState session, Channel<RawPacketFrame> outbound, _) =
                await CreateEnteredTutorialSessionAsync();

            NpcRuntimeState gate1Boss = session.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2020018);
            gate1Boss.CurrentHp = 50;
            session.X = gate1Boss.X - 180.0f;
            session.Y = gate1Boss.Y;
            session.Z = gate1Boss.Z;
            session.HasPlaintextPosition = true;
            session.CurrentTargetEntityId = gate1Boss.EntityId;
            session.ActiveCastMontageSeq = 46;
            session.InCombatStance = true;
            session.PendingCastEndAtUtc = DateTimeOffset.UtcNow.AddSeconds(5);
            session.ActionLockUntilUtc = DateTimeOffset.UtcNow.AddSeconds(5);
            session.PendingPlayerHits.Add(new PendingPlayerSkillImpact
            {
                ExecSyncDueAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(-20),
                DueAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(-10),
                TargetEntityId = gate1Boss.EntityId,
                CastSequence = 172,
                ActionSlot3 = 44,
                SkillHash = 1912482400u,
                EffectId = 1910778464u,
                RawDamage = 250,
                HitTimeMs = 198,
                ReactionFlags = 100,
                CooldownFeatureId = 120,
                IsFinalHitOfCast = true
            });

            // Simulate multi-hit Valiant Brawl (Hit 1 -> Hit 2 -> Hit 3 killing blow) to verify ALL stage hashes are ended
            session.ActiveCastSkillHashes.Add(1912351328u);
            session.ActiveCastSkillHashes.Add(1912482400u);
            session.ActiveCastSkillHashes.Add(1910516320u);

            InvokeStepPendingPlayerHits(sim, session, outbound.Writer, DateTimeOffset.UtcNow);
            IReadOnlyList<RawPacketFrame> killFrames = DrainUnpacked(outbound);

            HashSet<uint> endedInstanceHashes = killFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneSkillInstanceEndNotifyS2C)
                .Select(f => ZoneSkillInstanceEndNotify.Parser.ParseFrom(f.Payload.Span).InstanceHash)
                .ToHashSet();
            Assert(endedInstanceHashes.Contains(1912351328u) &&
                   endedInstanceHashes.Contains(1912482400u) &&
                   endedInstanceHashes.Contains(1910516320u),
                "Multi-hit killing blow must emit 0x1234443B for EVERY stage hash (Hit 1, Hit 2, Hit 3) so WASD never locks");
            Assert(session.ActiveCastSkillHashes.Count == 0,
                "ActiveCastSkillHashes must be cleared after cast completion");

            Assert(session.TutorialStage >= 1, $"Expected TutorialStage >= 1 after killing 2020018, got {session.TutorialStage}");
            Assert(session.PendingCastEndAtUtc is null && session.ActionLockUntilUtc == DateTimeOffset.MinValue && session.ActiveCastMontageSeq == 0,
                "First boss kill must immediately clear PendingCastEndAtUtc, ActionLockUntilUtc, and ActiveCastMontageSeq");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneSkillCastEndNotifyS2C),
                "First boss kill must emit 0x1234444A ZoneSkillCastEndNotifyS2C ([351])");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneSkillInstanceEndNotifyS2C),
                "First boss kill must emit 0x1234443B ZoneSkillInstanceEndNotifyS2C ([350])");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZonePlayerUnlockPosNotifyS2C),
                "First boss kill must emit 0x12347A3B ZonePlayerUnlockPosNotifyS2C");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneInputControlNotifyS2C &&
                                       ZoneInputControlNotify.Parser.ParseFrom(f.Payload.Span).UnknownField2 == 1),
                "First boss kill must emit 0x12346F66 ZoneInputControlNotify { UnknownField2 = 1 }");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneActorStateRemoveNotifyS2C &&
                                       ZoneActorStateRemoveNotify.Parser.ParseFrom(f.Payload.Span).StateHash == 1896908552u &&
                                       ZoneActorStateRemoveNotify.Parser.ParseFrom(f.Payload.Span).Sequence == 26),
                "First boss kill must remove combat-engagement actor state 1896908552u (seq=26) matching retail [271]");
            Assert(!killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneActorStateNotifyS2C &&
                                        ZoneActorStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash == 1896908552u),
                "First boss kill must NOT add a stale 1896908552u (StateFlagB=0) actor state on the dead target");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneTutorialStepEndNotifyS2C &&
                                       ZoneTutorialStepNotify.Parser.ParseFrom(f.Payload.Span).StepName == "1_Tutorial_FI_Combat_00"),
                "First boss kill must end 1_Tutorial_FI_Combat_00 (0x12346479) before starting 2_Tutorial_FI_Move_00");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneTutorialStepNotifyS2C &&
                                       ZoneTutorialStepNotify.Parser.ParseFrom(f.Payload.Span).StepName == "2_Tutorial_FI_Move_00"),
                "First boss kill must emit 2_Tutorial_FI_Move_00");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneWeaponSwapStatsS2C),
                "First boss kill must emit 0x12344437 stats refresh ([356])");

            // Subsequent WASD move packet must update Vaelor's coordinates cleanly with 0 snap-back packets
            float targetX = session.X + 320.0f;
            float targetY = session.Y + 180.0f;
            byte[] moveBytes = new ZoneMoveSyncBroadcast
            {
                EntityId = session.EntityId,
                State = new ZoneMoveState
                {
                    Position = new WorldVector3 { X = targetX, Y = targetY, Z = session.Z },
                    Heading = 51200u
                }
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMoveSyncC2S, moveBytes), outbound.Writer, CancellationToken.None);
            Assert(DrainUnpacked(outbound).Count == 0, "Post-boss-kill WASD move must not emit snap-back echo packets");
            Assert(MathF.Abs(session.X - targetX) < 0.01f && MathF.Abs(session.Y - targetY) < 0.01f,
                "Post-boss-kill WASD move must update Vaelor's coordinates cleanly");
        });

        await RunTestAsync("11. Hex-Exact Retail Parity for Quickslot/Settings/SkillGroup/SkillSet LMB & RMB Slots", async () =>
        {
            RequireFixture(pcapPath);
            IReadOnlyList<CapturedWorldFrame> retail = PcapNgWorldStreamReader.ReadPort11000Frames(pcapPath);

            var charRepo = new InMemoryCharacterRepository();
            var gameData = new InMemoryGameDataRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, gameData);
            var session = new WorldSessionState(Guid.NewGuid(), 11000);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            byte[] enterReq = new ZoneEnterRequest
            {
                SessionLabel = "Vaelor",
                Ticket = new GateWorldTransferTicket { TransferTicket = "hex-parity-test" }
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneCutsceneFinishC2S, new byte[24]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> local = DrainUnpacked(outbound);

            // 1. Byte-for-byte exact match against retail 231357.pcapng for QuickslotBarPresets (0x12341E6B),
            // GameplaySettings (0x12346F5E), and ActiveSkillGroup (0x1234687B)
            uint[] exactOps =
            [
                WorldOpcodes.ZoneQuickslotBarPresetsNotifyS2C,
                WorldOpcodes.ZoneGameplaySettingsNotifyS2C,
                WorldOpcodes.ZoneActiveSkillGroupNotifyS2C
            ];
            foreach (uint op in exactOps)
            {
                CapturedWorldFrame rf = retail.First(x => x.Direction == PacketDirection.S2C && x.Opcode == op);
                RawPacketFrame lf = local.First(x => x.Opcode == op);
                Assert(rf.Payload.AsSpan().SequenceEqual(lf.Payload.Span),
                    $"Opcode 0x{op:X8} must match retail 231357.pcapng byte-for-byte (Retail={rf.Payload.Length}B, Local={lf.Payload.Length}B)");
            }

            // 2. Equipment loadout (0x1234683A) must match retail 354B length
            CapturedWorldFrame retailEquip = retail.First(x => x.Direction == PacketDirection.S2C && x.Opcode == WorldOpcodes.ZoneEquipmentLoadoutNotifyS2C);
            RawPacketFrame localEquip = local.First(x => x.Opcode == WorldOpcodes.ZoneEquipmentLoadoutNotifyS2C);
            Assert(retailEquip.Payload.Length == localEquip.Payload.Length,
                $"0x1234683A equipment payload length mismatch: Retail={retailEquip.Payload.Length}B, Local={localEquip.Payload.Length}B");

            // 3. Active SkillSet bar (0x12346878) must place Greatsword LMB kPrimeSkill at index 0 and Valiant Brawl at index 1
            RawPacketFrame localBarFrame = local.Last(x => x.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C);
            ZoneActiveSkillBarNotify localBar = ZoneActiveSkillBarNotify.Parser.ParseFrom(localBarFrame.Payload.Span);
            Assert(localBar.Entries[0].SkillId == 1897506892u && localBar.Entries[0].EquippedVariantOrFlag == 1895908316u && localBar.Entries[0].UnknownField3 == 1,
                $"0x12346878[0] (LMB) must be 1897506892->1895908316 (f3=1), got {localBar.Entries[0].SkillId}->{localBar.Entries[0].EquippedVariantOrFlag} (f3={localBar.Entries[0].UnknownField3})");
            Assert(localBar.Entries[1].SkillId == 1897769536u && localBar.Entries[1].EquippedVariantOrFlag == 1912351328u,
                $"0x12346878[1] (RMB/kButton01) must be 1897769536->1912351328, got {localBar.Entries[1].SkillId}->{localBar.Entries[1].EquippedVariantOrFlag}");

            // 4. RMB cast while Valiant Brawl is on cooldown must reject cleanly and NEVER fall back to LMB basic attack
            NpcRuntimeState mob = session.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2020018);
            session.X = mob.X - 180.0f;
            session.Y = mob.Y;
            session.Z = mob.Z;
            session.HasPlaintextPosition = true;
            session.CurrentTargetEntityId = mob.EntityId;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(1897769536u, 1912351328u)), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(1897769536u, 1912351328u)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> cdRmbFrames = DrainUnpacked(outbound);
            Assert(!cdRmbFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C),
                "RMB pressed while on cooldown must NOT fall back to LMB basic attack (must emit 0 new 0x12344474)");
        });

        await RunTestAsync("12. Modular Skill Registry, Area Cleave, Chain Windows, CC Effects & Extensibility", async () =>
        {
            await Task.CompletedTask;
            var reg = LibertyCore.World.Combat.SkillDefinitionRegistry.Default;
            Assert(reg.Count >= 18, $"Expected >=18 tutorial skill definitions registered, got {reg.Count}");
            Assert(reg.GreatswordBasicChain.Count == 4, $"Expected 4 Greatsword LMB basic steps, got {reg.GreatswordBasicChain.Count}");
            Assert(reg.SecondaryBasicChain.Count == 3, $"Expected 3 Longbow/Secondary LMB basic steps, got {reg.SecondaryBasicChain.Count}");
            Assert(reg.TryGet(1911735536u)?.Effects.Any(e => e.Kind == LibertyCore.World.Combat.SkillEffectKind.Stun) == true,
                "Stunning Blow must carry Stun CC effect");
            Assert(reg.TryGet(1927947934u)?.Effects.Any(e => e.Kind == LibertyCore.World.Combat.SkillEffectKind.Bind) == true,
                "Ensnaring Arrow must carry Bind CC effect");

            // Verify timed follow-up chain window (Valiant Brawl -> Valiant Brawl II)
            var session = new WorldSessionState(Guid.NewGuid(), 11000) { CurrentHp = 4000, MaxHp = 5562 };
            DateTimeOffset now = DateTimeOffset.UtcNow;
            LibertyCore.World.Combat.SkillChainTracker.OnActiveSkillCast(session, reg, 1912351328u, now);
            Assert(LibertyCore.World.Combat.SkillChainTracker.IsChainOpen(session, 1912482400u, now.AddMilliseconds(500)),
                "Valiant Brawl cast must open Valiant Brawl II follow-up window");
            Assert(!LibertyCore.World.Combat.SkillChainTracker.IsChainOpen(session, 1912482400u, now.AddSeconds(5)),
                "Valiant Brawl II follow-up window must expire after 3000ms");

            // Verify AoE Arc cleave target resolution hits multiple nearby hostile NPCs
            var mobA = new NpcRuntimeState { EntityId = 9001, NpcTemplateId = 2020018, MaxHp = 2600, CurrentHp = 2600, IsHostile = true, X = 150, Y = 0, Z = 0 };
            var mobB = new NpcRuntimeState { EntityId = 9002, NpcTemplateId = 2020018, MaxHp = 2600, CurrentHp = 2600, IsHostile = true, X = 200, Y = 40, Z = 0 };
            var mobFar = new NpcRuntimeState { EntityId = 9003, NpcTemplateId = 2020018, MaxHp = 2600, CurrentHp = 2600, IsHostile = true, X = 900, Y = 0, Z = 0 };
            session.SpawnedNpcs[mobA.EntityId] = mobA;
            session.SpawnedNpcs[mobB.EntityId] = mobB;
            session.SpawnedNpcs[mobFar.EntityId] = mobFar;

            var cleaveArea = reg.TryGet(1934119240u)!.Area;
            List<NpcRuntimeState> cleaved = LibertyCore.World.Combat.SkillAreaResolver.ResolveTargets(session, cleaveArea, mobA, 0, 0, 0);
            Assert(cleaved.Count == 2 && cleaved.Contains(mobA) && cleaved.Contains(mobB),
                $"Greatsword Arc cleave must hit both nearby mobs (got {cleaved.Count})");

            // Verify Stun / Bind / HpHeal effect processor
            LibertyCore.World.Combat.SkillEffectProcessor.ApplyTargetHitEffects(mobA, reg.TryGet(1911735536u)!.Effects, now);
            Assert(mobA.StunnedUntilUtc > now, "Stunning Blow effect must stun target NPC");
            LibertyCore.World.Combat.SkillEffectProcessor.ApplyTargetHitEffects(mobB, reg.TryGet(1927947934u)!.Effects, now);
            Assert(mobB.BoundUntilUtc > now, "Ensnaring Arrow effect must bind target NPC");
            LibertyCore.World.Combat.SkillEffectProcessor.ApplyCastEffects(session, [new(LibertyCore.World.Combat.SkillEffectKind.HpHeal, Magnitude: 500)], now);
            Assert(session.CurrentHp == 4500, $"HpHeal effect must restore 500 HP (got {session.CurrentHp})");

            // Verify runtime extensibility: registering a new custom skill cleanly
            var customReg = new LibertyCore.World.Combat.SkillDefinitionRegistry();
            customReg.Register(new LibertyCore.World.Combat.SkillDefinition(
                "Custom Tornado Slash", 0x77000001u, 0x77000000u, 0x77000002u, 0,
                LibertyCore.World.Combat.SkillCategory.AoECleave, 400, 80, 0, 10000, 130, 2, 220, 200, 450, 1000, 1350, 120, 800,
                new LibertyCore.World.Combat.SkillAreaSpec(LibertyCore.World.Combat.SkillAreaShape.Circle, 400f, 360f, 5),
                [new(LibertyCore.World.Combat.SkillEffectKind.Stun, DurationMs: 1500)]), addToHotbar: true);
            Assert(customReg.TryGet(0x77000001u)?.Name == "Custom Tornado Slash" && customReg.HotbarSkills.Count == 1,
                "Custom skill registration must be immediately queryable");

            // Verify full client-probe hydration (17,017 skills + 1,171 weapon sets + 960 combos)
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            var fullCatalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            (int hSkills, int hBindings, int hCombos) = reg.HydrateFromCatalog(fullCatalog);
            Console.WriteLine($"   SkillDefinitionRegistry hydrated: Total={reg.Count}, CatalogSkills={hSkills}, WeaponBindings={hBindings}, ComboLinks={hCombos}, Greatsword={reg.GetWeaponSkills("Greatsword").Count}, Longbow={reg.GetWeaponSkills("Longbow").Count}, Spear={reg.GetWeaponSkills("Spear").Count}");
            Assert(hSkills >= 17000, $"Expected >=17000 hydrated client-probe skills, got {hSkills}");
            Assert(hBindings > 100, $"Expected >100 hydrated weapon SkillSet bindings, got {hBindings}");
            Assert(reg.GetWeaponSkills("Greatsword").Count > 0 && reg.GetWeaponSkills("Longbow").Count > 0 && reg.GetWeaponSkills("Spear").Count > 0,
                "Hydrated registry must index skills across Greatsword, Longbow, and Spear weapons");
        });

        await RunTestAsync("13. Retail CombatDamageCalculator (Crit, Glance, Heavy 2x, Evasion, Q Block & Zone 20202 Floor)", async () =>
        {
            await Task.CompletedTask;

            // 1. Normal hit vs Crit (MaxDamage lock + CritDamage mult) vs Glance (MinDamage lock)
            var baseAttacker = new CombatantStats(
                Level: 10, MinDamage: 100f, MaxDamage: 200f, Hit: 500f, Evasion: 100f,
                CriticalHit: 500f, Endurance: 100f, CriticalDamagePct: 0.50f, CriticalDamageResistPct: 0.10f,
                SkillDamageBoost: 0f, SkillDamageResistance: 0f, HeavyAttackChance: 0f, HeavyAttackEvasion: 0f,
                BonusDamage: 0f, Defense: 0f, DamageReduction: 0f);
            var baseDefender = new CombatantStats(
                Level: 10, MinDamage: 50f, MaxDamage: 80f, Hit: 200f, Evasion: 100f,
                CriticalHit: 100f, Endurance: 100f, CriticalDamagePct: 0f, CriticalDamageResistPct: 0.10f,
                SkillDamageBoost: 0f, SkillDamageResistance: 0f, HeavyAttackChance: 0f, HeavyAttackEvasion: 0f,
                BonusDamage: 0f, Defense: 0f, DamageReduction: 0f);
            var potency100 = new SkillPotency(1.0f, 0f, DamageType.Melee);

            // Crit roll (0.0 < 400/1400): locks to MaxDamage (200) * (1 + (0.50 - 0.10)) = 280
            DamageCalculationResult critHit = CombatDamageCalculator.CalculateHit(
                new DamageRollInput(baseAttacker, baseDefender, potency100, DefenderCurrentHp: 1000),
                nextDouble: () => 0.0);
            Assert(critHit.IsCritical && !critHit.IsGlancing && critHit.RawDamage == 280,
                $"Crit must lock MaxDamage=200 * 1.40 = 280, got Crit={critHit.IsCritical} Raw={critHit.RawDamage}");

            // Normal mid-roll (crit fails at 0.99, then interpolation roll = 0.50 -> 150)
            Queue<double> normalRolls = new([0.99, 0.50]);
            DamageCalculationResult normalHit = CombatDamageCalculator.CalculateHit(
                new DamageRollInput(baseAttacker, baseDefender, potency100, DefenderCurrentHp: 1000),
                nextDouble: () => normalRolls.Dequeue());
            Assert(!normalHit.IsCritical && !normalHit.IsGlancing && normalHit.RawDamage == 150,
                $"Normal 0.5 roll must interpolate to 150, got Raw={normalHit.RawDamage}");

            // Glance roll (Endurance 600 > CriticalHit 100, roll=0.0 < 500/1500): locks to MinDamage (100)
            CombatantStats lowCritAttacker = baseAttacker with { CriticalHit = 100f };
            CombatantStats highEndDefender = baseDefender with { Endurance = 600f };
            DamageCalculationResult glanceHit = CombatDamageCalculator.CalculateHit(
                new DamageRollInput(lowCritAttacker, highEndDefender, potency100, DefenderCurrentHp: 1000),
                nextDouble: () => 0.0);
            Assert(glanceHit.IsGlancing && !glanceHit.IsCritical && glanceHit.RawDamage == 100,
                $"Glance must lock MinDamage=100, got Glance={glanceHit.IsGlancing} Raw={glanceHit.RawDamage}");

            // 2. Heavy Attack (2x multiplier) and multi-hit independent per-hit evaluation
            CombatantStats heavyAttacker = baseAttacker with { CriticalHit = 100f, HeavyAttackChance = 1000f }; // 50% heavy
            Queue<double> multiRolls = new([
                0.50, 0.10, // Hit 0: normal 150 -> Heavy (0.10 < 0.50) -> 300
                0.50, 0.90  // Hit 1: normal 150 -> Not Heavy (0.90 >= 0.50) -> 150
            ]);
            DamageCalculationResult multiHit0 = CombatDamageCalculator.CalculateHit(
                new DamageRollInput(heavyAttacker, baseDefender, potency100, DefenderCurrentHp: 1000),
                nextDouble: () => multiRolls.Dequeue());
            DamageCalculationResult multiHit1 = CombatDamageCalculator.CalculateHit(
                new DamageRollInput(heavyAttacker, baseDefender, potency100, DefenderCurrentHp: 1000),
                nextDouble: () => multiRolls.Dequeue());
            Assert(multiHit0.IsHeavyAttack && multiHit0.RawDamage == 300 && !multiHit1.IsHeavyAttack && multiHit1.RawDamage == 150,
                $"Multi-hit must evaluate Heavy 2x independently per hit (Hit0={multiHit0.RawDamage}/Heavy={multiHit0.IsHeavyAttack}, Hit1={multiHit1.RawDamage}/Heavy={multiHit1.IsHeavyAttack})");

            // 3. Evasion miss (0 damage) & Q Block mitigation (partial 40% reduction + full parry)
            CombatantStats evasiveDefender = baseDefender with { Evasion = 1500f }; // excess=1000 -> 50% evade
            DamageCalculationResult evaded = CombatDamageCalculator.CalculateHit(
                new DamageRollInput(baseAttacker, evasiveDefender, potency100, DefenderCurrentHp: 1000),
                nextDouble: () => 0.10);
            Assert(evaded.IsEvaded && evaded.RawDamage == 0 && evaded.AppliedDamage == 0 && evaded.Flag21 == 0,
                $"Evaded hit must deal 0 damage with Flag21=0, got Evaded={evaded.IsEvaded} Raw={evaded.RawDamage}");

            Queue<double> partialBlockRolls = new([0.99, 0.50]);
            DamageCalculationResult partialBlock = CombatDamageCalculator.CalculateHit(
                new DamageRollInput(baseAttacker, baseDefender, potency100, IsDefenderBlocking: true, IsFullParry: false, DefenderCurrentHp: 1000),
                nextDouble: () => partialBlockRolls.Dequeue());
            Assert(partialBlock.IsBlocked && !partialBlock.IsFullParry && partialBlock.RawDamage == 90 && partialBlock.ReactionFlags == CombatDamageCalculator.BlockReactionFlags,
                $"Partial Q block must apply 40% reduction (150 * 0.60 = 90) & ReactionFlags=70, got Raw={partialBlock.RawDamage} Flags={partialBlock.ReactionFlags}");

            Queue<double> fullParryRolls = new([0.99, 0.50]);
            DamageCalculationResult fullParry = CombatDamageCalculator.CalculateHit(
                new DamageRollInput(baseAttacker, baseDefender, potency100, IsDefenderBlocking: true, IsFullParry: true, DefenderCurrentHp: 1000),
                nextDouble: () => fullParryRolls.Dequeue());
            Assert(fullParry.IsBlocked && fullParry.IsFullParry && fullParry.AppliedDamage == 0 &&
                   fullParry.EffectId == CombatDamageCalculator.FullParryEffectId &&
                   fullParry.SkillHash == CombatDamageCalculator.FullParrySkillHash &&
                   fullParry.HitCount == CombatDamageCalculator.FullParryHitCount,
                "Full Q parry must negate damage and emit retail parry EffectId/SkillHash/HitCount");

            // 4. Tutorial Zone 20202 non-lethal HP floor (CurrentHp >= 1)
            Queue<double> lethalRolls = new([0.99, 0.50]);
            DamageCalculationResult tutorialFloorHit = CombatDamageCalculator.CalculateHit(
                new DamageRollInput(baseAttacker, baseDefender, potency100, DefenderCurrentHp: 50, EnforceNonLethalFloor: true),
                nextDouble: () => lethalRolls.Dequeue());
            int remainingTutorialHp = 50 - tutorialFloorHit.AppliedDamage;
            Assert(tutorialFloorHit.RawDamage == 150 && tutorialFloorHit.AppliedDamage == 49 && remainingTutorialHp == 1,
                $"Tutorial Zone 20202 non-lethal floor must clamp HP >= 1, got Applied={tutorialFloorHit.AppliedDamage} RemHp={remainingTutorialHp}");
        });

        await RunTestAsync("14. Catalog-Driven Zone/NPC/Skill Resolution & Postgres-Only Persistence Guard", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            var catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            // 1. Zones 20202 and 20212 resolve coordinates & yaw directly from embedded tools/data/zones.json
            Assert(embeddedRepo.Zones.TryGetValue(20202, out var tutorialZone) &&
                   MathF.Abs(tutorialZone.PosX - (-856133.625f)) < 1.0f &&
                   tutorialZone.Yaw == 37864,
                "Zone 20202 spawn must resolve from embedded tools/data/zones.json");
            Assert(embeddedRepo.Zones.TryGetValue(20212, out var openWorldZone) &&
                   MathF.Abs(openWorldZone.PosX - (-881360.25f)) < 1.0f &&
                   openWorldZone.IsSafePoint,
                "Zone 20212 safe point must resolve from embedded tools/data/zones.json");

            // 2. Hostile tutorial NPCs resolve directly from embedded tools/data/npcs.json & world_npcs.json
            Assert(catalog.Npcs.TryGetValue(2020018, out var gate1Npc) && gate1Npc.IsHostile && gate1Npc.MaxHp > 0,
                "Tutorial Gate 1 NPC (2020018) hostility & HP must resolve from embedded tools/data/npcs.json");
            Assert(catalog.NpcSpawnsByEntity is not null &&
                   catalog.NpcSpawnsByEntity.Values.Any(s => s.NpcTemplateId == 2020020 && s.IsHostile),
                "Tutorial Room 2 NPC (2020020) spawn & hostility must resolve from embedded tools/data/world_npcs.json");

            // 3. PersistenceServiceCollectionExtensions enforces Postgres-only mutable storage (no JSON file fallback)
            var emptyConfig = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            bool threwOnMissingPg = false;
            try
            {
                LibertyCore.Shared.Persistence.PersistenceServiceCollectionExtensions.AddLibertyCorePersistence(services, emptyConfig);
            }
            catch (InvalidOperationException)
            {
                threwOnMissingPg = true;
            }

            Assert(threwOnMissingPg,
                "AddLibertyCorePersistence must require ConnectionStrings:DefaultConnection with zero JSON character fallback");
        });

        await RunTestAsync("15. ESC Menu: Escape Warp, Return to Character Selection & Skills Menu (121929.pcapng)", async () =>
        {
            (WorldPacketRouter router, WorldSimulationEngine sim, WorldSessionState session, Channel<RawPacketFrame> outbound, _) =
                await CreateEnteredTutorialSessionAsync();

            // 1. Skills Menu ('K') sync: C2S 0x1234686D -> S2C 0x1234686E
            await router.HandleFrameAsync(
                session,
                new RawPacketFrame(WorldOpcodes.ZoneSkillMenuSyncRequestC2S, new byte[] { 0x5A, 0xA9, 0x2B, 0x3C }),
                outbound.Writer,
                CancellationToken.None);
            IReadOnlyList<RawPacketFrame> skillMenuFrames = DrainUnpacked(outbound);
            RawPacketFrame skillMenuAck = skillMenuFrames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneSkillMenuSyncResponseS2C);
            Assert(skillMenuAck.Opcode == WorldOpcodes.ZoneSkillMenuSyncResponseS2C, "C2S 0x1234686D must emit S2C 0x1234686E Skills Menu sync response");
            var skillMenuMsg = ZoneSkillMenuSyncResponse.Parser.ParseFrom(skillMenuAck.Payload.Span);
            Assert(skillMenuMsg.SyncState.Length == 2, $"Expected 2-byte Skills Menu sync_state, got {skillMenuMsg.SyncState.Length}");

            // 2. ESC -> Escape: C2S 0x12344434 -> cast/ack/lock -> 10.5s tick -> 0x12347A6C + 0x12344432 -> C2S 0x12347A6D -> 0x12347A79 + input unlock
            session.X = -850000.0f;
            session.Y = 635000.0f;
            session.Z = -50000.0f;
            session.HasPlaintextPosition = true;
            await router.HandleFrameAsync(
                session,
                new RawPacketFrame(WorldOpcodes.ZoneEscapeRequestC2S, new byte[15]),
                outbound.Writer,
                CancellationToken.None);
            IReadOnlyList<RawPacketFrame> escapeStartFrames = DrainUnpacked(outbound);
            Assert(escapeStartFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEscapeAckS2C), "C2S 0x12344434 must emit S2C 0x12344435 Escape ack");
            Assert(escapeStartFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C), "C2S 0x12344434 must emit S2C 0x12344474 Escape cast");
            Assert(session.PendingEscapeWarpAtUtc is not null, "Escape request must schedule PendingEscapeWarpAtUtc");

            sim.StepPendingEscapeWarp(session, outbound.Writer, session.PendingEscapeWarpAtUtc!.Value.AddMilliseconds(50));
            IReadOnlyList<RawPacketFrame> escapeWarpFrames = DrainUnpacked(outbound);
            RawPacketFrame warpFrame = escapeWarpFrames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneEscapeWarpNotifyS2C);
            Assert(warpFrame.Opcode == WorldOpcodes.ZoneEscapeWarpNotifyS2C, "Escape completion must emit S2C 0x12347A6C ZoneEscapeWarpNotify");
            Assert(escapeWarpFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEscapeTeleportTriggerS2C), "Escape completion must emit S2C 0x12344432");
            var warpMsg = ZoneEscapeWarpNotify.Parser.ParseFrom(warpFrame.Payload.Span);
            Assert(warpMsg.Reason == 13u && warpMsg.Destination is not null && warpMsg.Destination.X != 0f,
                "ZoneEscapeWarpNotify must carry Reason=13 and safe-point coordinates");

            await router.HandleFrameAsync(
                session,
                new RawPacketFrame(WorldOpcodes.ZoneEscapeWarpAckC2S, ReadOnlyMemory<byte>.Empty),
                outbound.Writer,
                CancellationToken.None);
            IReadOnlyList<RawPacketFrame> escapeConfirmFrames = DrainUnpacked(outbound);
            Assert(escapeConfirmFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEscapePositionConfirmS2C),
                "C2S 0x12347A6D must emit S2C 0x12347A79 position confirmation");
            Assert(escapeConfirmFrames.Any(f =>
                f.Opcode == WorldOpcodes.ZoneInputControlNotifyS2C &&
                ZoneInputControlNotify.Parser.ParseFrom(f.Payload.Span).UnknownField2 == 1),
                "C2S 0x12347A6D must emit S2C 0x12346F66 (#2=1) input unlock");

            // 3. ESC -> Return to Character Selection: C2S 0x12347F60 -> S2C 0x12347F61 + S2C 0x12347F64 (UUID reconnect ticket)
            await router.HandleFrameAsync(
                session,
                new RawPacketFrame(WorldOpcodes.ZoneReturnToCharSelectRequestC2S, ReadOnlyMemory<byte>.Empty),
                outbound.Writer,
                CancellationToken.None);
            IReadOnlyList<RawPacketFrame> charSelectFrames = DrainUnpacked(outbound);
            Assert(charSelectFrames.Any(f => f.Opcode == WorldOpcodes.ZoneReturnToCharSelectAckS2C),
                "C2S 0x12347F60 must emit S2C 0x12347F61 ack");
            RawPacketFrame returnNotifyFrame = charSelectFrames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneReturnToCharSelectNotifyS2C);
            Assert(returnNotifyFrame.Opcode == WorldOpcodes.ZoneReturnToCharSelectNotifyS2C, "C2S 0x12347F60 must emit S2C 0x12347F64 handoff ticket");
            var returnNotify = ZoneReturnToCharSelectNotify.Parser.ParseFrom(returnNotifyFrame.Payload.Span);
            Assert(returnNotify.Ticket is not null &&
                   Guid.TryParse(returnNotify.Ticket.TransferTicket, out _) &&
                   returnNotify.Ticket.UnknownField2 == 10936,
                "ZoneReturnToCharSelectNotify must carry a valid UUID ticket and UnknownField2=10936");
        });

        await RunTestAsync("16. Gate 1 Greatsword Hotbar Skill Routing, Cooldown Isolation & Real-Time Boss HP Sync", async () =>
        {
            (WorldPacketRouter router, WorldSimulationEngine sim, WorldSessionState session, Channel<RawPacketFrame> outbound, _) =
                await CreateEnteredTutorialSessionAsync();

            NpcRuntimeState boss1 = session.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2020018);
            session.X = boss1.X - 180.0f;
            session.Y = boss1.Y;
            session.Z = boss1.Z;
            session.HasPlaintextPosition = true;

            // 1. Verify BuildNpcSpawnNotify sends real MaxHp & CurrentHp in Group6/Group7 (never hardcoded 1008)
            ZoneNpcSpawnNotify spawnProto = WorldPacketRouter.BuildNpcSpawnNotify(boss1);
            Assert(spawnProto.Group6?.TabId == boss1.MaxHp && spawnProto.Group7?.TabId == boss1.CurrentHp,
                $"BuildNpcSpawnNotify must populate Group6=MaxHp ({boss1.MaxHp}) and Group7=CurrentHp ({boss1.CurrentHp}), got {spawnProto.Group6?.TabId}/{spawnProto.Group7?.TabId}");

            // 2. TargetSelect (0x12346F23) must lock the exact entity id sent by the client — never auto-fire a basic attack
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneTargetSelectC2S, TargetSelectPayload(boss1.EntityId)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> targetFrames = DrainUnpacked(outbound);
            Assert(session.CurrentTargetEntityId == boss1.EntityId,
                $"TargetSelect (0x12346F23) must lock target {boss1.EntityId}, got {session.CurrentTargetEntityId}");
            Assert(!targetFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C),
                "TargetSelect (0x12346F23) must not auto-fire a basic attack");

            // 3. Real 0x12344473 hotbar cast payloads must cast Greatsword active skills
            //    (1912351328/1911937964/1911735536/1934119240) with CooldownFeatureId (120/122/124/128),
            //    NOT basic attack 1895908316u.
            (uint BaseHash, uint ExpectedHash, int ExpectedFeatureId)[] expectedGsHotbar =
            [
                (1897769536u, 1912351328u, 120),
                (1898294348u, 1911937964u, 122),
                (1898032096u, 1911735536u, 124),
                (1898819232u, 1934119240u, 128)
            ];

            int prevHp = boss1.CurrentHp;
            foreach ((uint baseHash, uint expectedHash, int expectedFeatureId) in expectedGsHotbar)
            {
                session.ActionLockUntilUtc = DateTimeOffset.MinValue;
                session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
                session.AutoAttackEngaged = false;

                await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(baseHash, expectedHash)), outbound.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> castFrames = DrainUnpacked(outbound);
                ZoneEntityCombatStateNotify castNotify = ZoneEntityCombatStateNotify.Parser.ParseFrom(
                    castFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C).Payload.Span);
                Assert(castNotify.StateHash == expectedHash,
                    $"Standalone 57B hotbar cast must execute Greatsword active 0x{expectedHash:X8}, got 0x{castNotify.StateHash:X8}");

                RawPacketFrame cdFrame = castFrames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C);
                Assert(cdFrame.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
                    $"Greatsword active 0x{expectedHash:X8} must emit 0x12346F72 cooldown");
                ZoneTutorialFeatureUnlockNotify cdNotify = ZoneTutorialFeatureUnlockNotify.Parser.ParseFrom(cdFrame.Payload.Span);
                Assert(cdNotify.Entries.Count == 1 && cdNotify.Entries[0].FeatureId == expectedFeatureId,
                    $"Expected CooldownFeatureId {expectedFeatureId}, got {cdNotify.Entries.FirstOrDefault()?.FeatureId}");

                // 4. Advance pending hits one by one and verify boss1.CurrentHp drops & live hit/HP packets emit on EVERY hit
                Assert(session.PendingPlayerHits.Count > 0, $"Skill 0x{expectedHash:X8} must enqueue PendingPlayerHits against boss1");
                while (session.PendingPlayerHits.Count > 0 && boss1.CurrentHp > 0)
                {
                    DateTimeOffset nextDue = session.PendingPlayerHits[0].DueAtUtc.AddMilliseconds(5);
                    InvokeStepPendingPlayerHits(sim, session, outbound.Writer, nextDue);
                    IReadOnlyList<RawPacketFrame> hitFrames = DrainUnpacked(outbound);
                    RawPacketFrame hitFrame = hitFrames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneSkillHitEffectNotifyS2C);
                    Assert(hitFrame.Opcode == WorldOpcodes.ZoneSkillHitEffectNotifyS2C,
                        "Each maturing hit must emit S2C 0x12344A7F ZoneSkillHitEffectNotify");
                    ZoneSkillHitEffectNotify hitProto = ZoneSkillHitEffectNotify.Parser.ParseFrom(hitFrame.Payload.Span);
                    Assert(boss1.CurrentHp < prevHp && hitProto.RemainingHp.Value == boss1.CurrentHp,
                        $"Boss HP must drop live on each hit (prev={prevHp}, now={boss1.CurrentHp}, wire={hitProto.RemainingHp.Value})");
                    Assert(!hitFrames.Any(f => f.Opcode == WorldOpcodes.ZoneActorStateNotifyS2C),
                        "Normal hits must NOT stack 0x12344A7B (1896908552u) combat-lock states on the player");

                    prevHp = boss1.CurrentHp;
                }

                if (boss1.CurrentHp <= 0)
                {
                    break;
                }
            }

            // 5. Clicking a hotbar skill that is on cooldown must reject cleanly (never fall back to another skill)
            if (boss1.CurrentHp > 0)
            {
                session.ActionLockUntilUtc = DateTimeOffset.MinValue;
                session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
                await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(1897769536u, 1912351328u)), outbound.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> cdFrames = DrainUnpacked(outbound);
                Assert(!cdFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C) &&
                       cdFrames.Any(f => f.Opcode == WorldOpcodes.ZoneSkillCastEndNotifyS2C),
                    "Hotbar skill on cooldown must reject cleanly with ZoneSkillCastEndNotifyS2C and no cast start");
                Assert(!cdFrames.Any(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C),
                    "Rejected hotbar skill must not emit 0x12346F72 cooldown sweeps");
            }

            // 6. Fresh-session C2S 0x12344457 (6B) with ActionLockUntilUtc == DateTimeOffset.MinValue must not throw
            //    ArgumentOutOfRangeException and must fire a 0-MP LMB basic attack cleanly.
            if (boss1.CurrentHp > 0)
            {
                session.PendingPlayerHits.Clear();
                session.ActionLockUntilUtc = DateTimeOffset.MinValue;
                session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
                session.LastSkillCastUtc = DateTimeOffset.MinValue;
                session.AutoAttackBlockedUntilUtc = DateTimeOffset.MinValue;
                int mpBeforeTrigger = session.CurrentMp;
                await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneSkillTriggerC2S, TriggerPayload()), outbound.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> triggerFrames = DrainUnpacked(outbound);
                Assert(triggerFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C),
                    "Fresh-session C2S 0x12344457 must emit S2C 0x12344474 basic attack without throwing");
                Assert(session.CurrentMp == mpBeforeTrigger,
                    "Fresh-session C2S 0x12344457 basic attack must cost 0 MP");
                Assert(!triggerFrames.Any(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C),
                    "Fresh-session C2S 0x12344457 basic attack must not emit 0x12346F72 hotbar cooldown sweeps");

                // 7. Follow-up 57B 0x12344473 arriving ~430ms after C2S 0x12344457 (as seen in 152442.log) must be
                //    absorbed/routed as basic attack and must NEVER trigger Greatsword hotbar cooldowns (120/122/124/128).
                session.AutoAttackEngagedUtc = DateTimeOffset.UtcNow.AddMilliseconds(-430);
                session.LastAutoAttackUtc = DateTimeOffset.UtcNow.AddMilliseconds(-430);
                session.ActionLockUntilUtc = DateTimeOffset.MinValue;
                session.SkillCooldownsUtc.Clear();
                await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, BasicCastPayload(1896825994u)), outbound.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> followUpFrames = DrainUnpacked(outbound);
                Assert(followUpFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C) &&
                       !followUpFrames.Any(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C),
                    "Follow-up basic cast after 0x12344457 must never trigger hotbar skill cooldowns");
            }
        });

        await RunTestAsync("17. Retail Tutorial Ground Shimmer Trail (0x12344453/54 CS_FI_FD_NightmareGuide) & Stage Progression", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var director = new LibertyCore.World.Handlers.TutorialDirector(
                NullLogger<LibertyCore.World.Handlers.TutorialDirector>.Instance,
                embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                EntityId = 20000001UL,
                ZoneId = WorldPacketRouter.TutorialZoneId,
                CutsceneCompleted = true,
                X = -856133.6f,
                Y = 630478.2f,
                Z = -51117.0f,
                HasPlaintextPosition = true
            };
            DateTimeOffset now = DateTimeOffset.UtcNow;

            // 1. Boss 1 (2020018) defeat -> starts CS_FI_FD_NightmareGuide (0x12344453) + 2_Tutorial_FI_Move_00 from catalog
            var boss1 = new NpcRuntimeState { EntityId = 26420702UL, NpcTemplateId = 2020018, MaxHp = 2600, CurrentHp = 0, IsHostile = true };
            director.AdvanceOnNpcDefeated(session, boss1, now, outbound.Writer);
            IReadOnlyList<RawPacketFrame> stage1Frames = DrainUnpacked(outbound);
            RawPacketFrame guideStart = stage1Frames.FirstOrDefault(f =>
                f.Opcode == WorldOpcodes.ZoneLevelSequenceStartNotifyS2C &&
                ZoneLevelSequenceStartNotify.Parser.ParseFrom(f.Payload.Span).SequenceName == LibertyCore.World.Handlers.TutorialDirector.NightmareGuideSequence);
            Assert(guideStart.Opcode == WorldOpcodes.ZoneLevelSequenceStartNotifyS2C,
                "Boss 1 defeat must emit S2C 0x12344453 (START) for CS_FI_FD_NightmareGuide ground shimmer trail");
            var guideMsg = ZoneLevelSequenceStartNotify.Parser.ParseFrom(guideStart.Payload.Span);
            Assert(guideMsg.StartTime is not null && guideMsg.StartTime.Seconds > 0,
                "CS_FI_FD_NightmareGuide 0x12344453 must include a valid StartTime timestamp");
            Assert(stage1Frames.Any(f =>
                f.Opcode == WorldOpcodes.ZoneTutorialStepNotifyS2C &&
                ZoneTutorialStepNotify.Parser.ParseFrom(f.Payload.Span).StepName == "2_Tutorial_FI_Move_00"),
                "Boss 1 defeat must emit 2_Tutorial_FI_Move_00 tutorial step");

            // 2. Boss 2 (2020020) defeat -> starts NightmareThunder / NightmareThunder_Low via 0x12344453
            var boss2 = new NpcRuntimeState { EntityId = 26512610UL, NpcTemplateId = 2020020, MaxHp = 2600, CurrentHp = 0, IsHostile = true };
            director.AdvanceOnNpcDefeated(session, boss2, now, outbound.Writer);
            IReadOnlyList<RawPacketFrame> stage2Frames = DrainUnpacked(outbound);
            Assert(stage2Frames.Any(f =>
                f.Opcode == WorldOpcodes.ZoneLevelSequenceStartNotifyS2C &&
                ZoneLevelSequenceStartNotify.Parser.ParseFrom(f.Payload.Span).SequenceName == LibertyCore.World.Handlers.TutorialDirector.NightmareThunderSequence),
                "Boss 2 defeat must emit S2C 0x12344453 (START) for CS_FI_FD_NightmareThunder");

            // 3. Boss 3 (20060008) defeat -> clears FogWall 8247672 and STOPs CS_FI_FD_NightmareBaseLight_Wall via 0x12344454
            var boss3 = new NpcRuntimeState { EntityId = 26512620UL, NpcTemplateId = 20060008, MaxHp = 2600, CurrentHp = 0, IsHostile = true };
            director.AdvanceOnNpcDefeated(session, boss3, now, outbound.Writer);
            IReadOnlyList<RawPacketFrame> stage3Frames = DrainUnpacked(outbound);
            Assert(stage3Frames.Any(f =>
                f.Opcode == WorldOpcodes.ZoneLevelSequenceStopNotifyS2C &&
                ZoneAudioCueNotify.Parser.ParseFrom(f.Payload.Span).CueName == LibertyCore.World.Handlers.TutorialDirector.NightmareWallLightSequence),
                "Boss 3 defeat must emit S2C 0x12344454 (STOP) for CS_FI_FD_NightmareBaseLight_Wall");
            Assert(stage3Frames.Any(f =>
                f.Opcode == WorldOpcodes.ZonePropStateNotifyS2C &&
                ZonePropStateNotify.Parser.ParseFrom(f.Payload.Span).StateName == "FOS_OneState_FogWall_kLeave"),
                "Boss 3 defeat must emit FOS_OneState_FogWall_kLeave to open FogWall 8247672");
            Assert(stage3Frames.Any(f =>
                f.Opcode == WorldOpcodes.ZoneQuestTimerStartS2C &&
                ZoneQuestTimestampNotify.Parser.ParseFrom(f.Payload.Span).EntryId == LibertyCore.World.Handlers.TutorialDirector.ContentWeaponSwap),
                "Boss 3 defeat / Weapon Swap prompt must emit S2C 0x12344629 CO_WeaponSwap (0x454B381629124EA3) to unlock 'Y'");

            // 3b. Boss 2 Fury Attack defense unlock must emit S2C 0x12344629 CO_Skill (0x454B381B2910BC58) to unlock Skills Tab ('K')
            session.Room2CodexUnlockFallbackUtc = now.AddSeconds(-1);
            director.StepEncounterTriggers(session, now, outbound.Writer);
            IReadOnlyList<RawPacketFrame> defUnlockFrames = DrainUnpacked(outbound);
            Assert(defUnlockFrames.Any(f =>
                f.Opcode == WorldOpcodes.ZoneQuestTimerStartS2C &&
                ZoneQuestTimestampNotify.Parser.ParseFrom(f.Payload.Span).EntryId == LibertyCore.World.Handlers.TutorialDirector.ContentSkillTab),
                "Boss 2 Fury Defense unlock must emit S2C 0x12344629 CO_Skill (0x454B381B2910BC58) to unlock Skills Tab");

            // 3c. Room 4 enemy (2020048) defeat -> Stage 3 unlocks CO_PolymorphMobility (0x1234462D + 0x12344629) + Dash Morph 1000202u
            var room4Mob = new NpcRuntimeState { EntityId = 26284886UL, NpcTemplateId = 2020048, MaxHp = 2600, CurrentHp = 0, IsHostile = true };
            director.AdvanceOnNpcDefeated(session, room4Mob, now, outbound.Writer);
            IReadOnlyList<RawPacketFrame> morphUnlockFrames = DrainUnpacked(outbound);
            Assert(morphUnlockFrames.Any(f =>
                f.Opcode == WorldOpcodes.ZoneQuestTimerStartS2C &&
                ZoneQuestTimestampNotify.Parser.ParseFrom(f.Payload.Span).EntryId == LibertyCore.World.Handlers.TutorialDirector.ContentPolymorphMobility),
                "Room 4 enemy defeat must emit S2C 0x12344629 CO_PolymorphMobility (0x454B385F2828CEB4) to unlock Dash Morph");
            Assert(morphUnlockFrames.Any(f => f.Opcode == WorldOpcodes.ZoneDashMorphEquipAckS2C),
                "Room 4 enemy defeat must emit S2C 0x12346FAB Dash Morph equip ack (1000202u)");

            // 4. Boss 4 (2020016) HP floor -> STOPs CS_FI_FD_NightmareGuide via 0x12344454 on closing cutscene
            var boss4 = new NpcRuntimeState { EntityId = 26683400UL, NpcTemplateId = 2020016, MaxHp = 2600, CurrentHp = 26, IsHostile = true };
            director.TriggerBossThresholdCutscene(session, boss4, now, outbound.Writer);
            IReadOnlyList<RawPacketFrame> stage4Frames = DrainUnpacked(outbound);
            Assert(stage4Frames.Any(f =>
                f.Opcode == WorldOpcodes.ZoneLevelSequenceStopNotifyS2C &&
                ZoneAudioCueNotify.Parser.ParseFrom(f.Payload.Span).CueName == LibertyCore.World.Handlers.TutorialDirector.NightmareGuideSequence),
                "Boss 4 cutscene must emit S2C 0x12344454 (STOP) for CS_FI_FD_NightmareGuide");
        });

        await RunTestAsync("18. Open World (20212) Spawn Unlock (No Cutscene Root Lock, 15 NPCs & Features Unlocked)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            charRepo.Character.ZoneId = (int)WorldPacketRouter.OpenWorldZoneId;
            charRepo.Character.PosX = -881360.25f;
            charRepo.Character.PosY = 617221.8125f;
            charRepo.Character.PosZ = -43119.6172f;
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var session = new WorldSessionState(Guid.NewGuid(), 11003);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            byte[] enterReq = new ZoneEnterRequest
            {
                SessionLabel = "KastletonTest",
                Ticket = new GateWorldTransferTicket { TransferTicket = "test-20212" }
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);

            IReadOnlyList<RawPacketFrame> frames = DrainUnpacked(outbound);
            bool hasCutsceneRootAdd = frames.Any(f =>
                f.Opcode == WorldOpcodes.ZoneActorStateNotifyS2C &&
                ZoneActorStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash is 1891494238u or 1901294888u);
            Assert(!hasCutsceneRootAdd, "Open World (20212) must NOT emit tutorial cutscene root-lock actor states 1891494238/1901294888");

            uint[] removedHashes = frames
                .Where(f => f.Opcode == WorldOpcodes.ZoneActorStateRemoveNotifyS2C)
                .Select(f => ZoneActorStateRemoveNotify.Parser.ParseFrom(f.Payload.Span).StateHash)
                .ToArray();
            Assert(removedHashes.Contains(1891494238u) && removedHashes.Contains(1901294888u),
                "Open World (20212) must emit ZoneActorStateRemoveNotifyS2C for both 1891494238 and 1901294888");

            bool hasInputUnlock = frames.Any(f =>
                f.Opcode == WorldOpcodes.ZoneInputControlNotifyS2C &&
                !f.Payload.IsEmpty &&
                ZoneInputControlNotify.Parser.ParseFrom(f.Payload.Span).UnknownField2 == 1);
            Assert(hasInputUnlock, "Open World (20212) must emit ZoneInputControlNotifyS2C with UnknownField2=1");
            Assert(frames.Any(f => f.Opcode == WorldOpcodes.ZonePlayerUnlockPosNotifyS2C),
                "Open World (20212) must emit ZonePlayerUnlockPosNotifyS2C");
            Assert(session.CutsceneCompleted, "Open World (20212) must mark CutsceneCompleted=true");
            Assert(session.SpawnedNpcs.Count == 15, $"Expected 15 spawned NPCs in Zone 20212, got {session.SpawnedNpcs.Count}");
        });

        await RunTestAsync("19. Open World (20212) Direct Kastleton Map Transition, Relog Anchor & Catalog NPC Spawn", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var session = new WorldSessionState(Guid.NewGuid(), 11000) { ZoneId = WorldPacketRouter.TutorialZoneId };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            const float kX = -466434.72f;
            const float kY = 569385.0f;
            const float kZ = -50012.0f;
            await router.TriggerMapTransitionAsync(session, WorldPacketRouter.OpenWorldZoneId, outbound.Writer, CancellationToken.None, kX, kY, kZ);

            IReadOnlyList<RawPacketFrame> transFrames = DrainUnpacked(outbound);
            RawPacketFrame mapEnterFrame = transFrames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneMapEnterNotifyS2C);
            Assert(mapEnterFrame.Opcode == WorldOpcodes.ZoneMapEnterNotifyS2C, "TriggerMapTransitionAsync must emit ZoneMapEnterNotifyS2C");
            var mapEnter = ZoneMapEnterNotify.Parser.ParseFrom(mapEnterFrame.Payload.Span);
            Assert(mapEnter.ZoneId == WorldPacketRouter.SolisiumWireMapId, $"Expected Solisium wire MapId 20000, got {mapEnter.ZoneId}");
            Assert(MathF.Abs(mapEnter.Position.X - kX) < 0.1f && MathF.Abs(mapEnter.Position.Y - kY) < 0.1f && MathF.Abs(mapEnter.Position.Z - kZ) < 0.1f,
                "ZoneMapEnterNotifyS2C must carry direct Kastleton override coordinates");
            Assert(charRepo.SavedPositions.Any(p => p.ZoneId == 20212 && MathF.Abs(p.X - kX) < 0.1f && MathF.Abs(p.Y - kY) < 0.1f),
                "Direct Kastleton transition must persist coordinates to character repository");

            // Relog into Kastleton must initialize AnchorX/Y/Z and HasPlaintextPosition
            charRepo.Character.ZoneId = (int)WorldPacketRouter.OpenWorldZoneId;
            charRepo.Character.PosX = kX;
            charRepo.Character.PosY = kY;
            charRepo.Character.PosZ = kZ;
            var relogSession = new WorldSessionState(Guid.NewGuid(), 11003);
            var relogOutbound = Channel.CreateUnbounded<RawPacketFrame>();
            byte[] enterReq = new ZoneEnterRequest
            {
                SessionLabel = "KastletonRelog",
                Ticket = new GateWorldTransferTicket { TransferTicket = "test-kastleton-relog" }
            }.ToByteArray();
            await router.HandleFrameAsync(relogSession, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), relogOutbound.Writer, CancellationToken.None);
            Assert(relogSession.HasPlaintextPosition && MathF.Abs(relogSession.AnchorX - kX) < 0.1f && MathF.Abs(relogSession.AnchorY - kY) < 0.1f,
                "Relogging into Kastleton must initialize AnchorX/Y/Z and HasPlaintextPosition=true");

            // Spawn an authentic catalog NPC (2010057) next to the player
            NpcRuntimeState? spawned = await router.SpawnCatalogNpcAsync(relogSession, 2010057, kX + 250.0f, kY, kZ, hostileOverride: true, relogOutbound.Writer, CancellationToken.None);
            Assert(spawned is not null && relogSession.SpawnedNpcs.ContainsKey(spawned.EntityId),
                "SpawnCatalogNpcAsync must register authentic catalog NPC in SpawnedNpcs");
            IReadOnlyList<RawPacketFrame> spawnFrames = DrainUnpacked(relogOutbound);
            Assert(spawnFrames.Any(f => f.Opcode == WorldOpcodes.ZoneNpcSpawnNotifyS2C),
                "SpawnCatalogNpcAsync must emit ZoneNpcSpawnNotifyS2C (0x12346F68)");
        });

        await RunTestAsync("20. Open World (20212) Kill Loop: 35s Respawn Queue, XP & Level-Up via levels.json (No Tutorial Triggers)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var director = new LibertyCore.World.Handlers.TutorialDirector(
                NullLogger<LibertyCore.World.Handlers.TutorialDirector>.Instance,
                embeddedRepo);
            var combatEngine = new LibertyCore.World.Handlers.CombatAndSkillEngine(
                NullLogger<LibertyCore.World.Handlers.CombatAndSkillEngine>.Instance,
                director,
                embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                EntityId = 20000001UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                Level = 1,
                Experience = 0,
                X = -466434.72f,
                Y = 569385.0f,
                Z = -50012.0f,
                HasPlaintextPosition = true
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            DateTimeOffset now = DateTimeOffset.UtcNow;

            var mob1 = new NpcRuntimeState
            {
                EntityId = 26900001UL,
                NpcTemplateId = 2010057,
                Level = 10, // 10 * 120 = 1200 XP > level 1 threshold (1028)
                MaxHp = 100,
                CurrentHp = 100,
                IsHostile = true,
                X = -466234.72f,
                Y = 569385.0f,
                Z = -50012.0f
            };
            session.SpawnedNpcs[mob1.EntityId] = mob1;
            session.PendingPlayerHits.Add(new PendingPlayerSkillImpact
            {
                TargetEntityId = mob1.EntityId,
                SkillHash = 0x710143DCu,
                EffectId = 1,
                CastSequence = 1,
                RawDamage = 200,
                ReactionFlags = 0,
                CooldownFeatureId = 0,
                ActionSlot3 = 100,
                IsFinalHitOfCast = true,
                HitTimeMs = 200,
                DueAtUtc = now.AddMilliseconds(-10),
                ExecSyncDueAtUtc = now.AddMilliseconds(-50),
                ExecSyncSent = true
            });

            combatEngine.StepPendingPlayerHits(session, outbound.Writer, now);
            DrainUnpacked(outbound);

            Assert(session.RespawningNpcs.Count == 1 && session.RespawningNpcs[0].RespawnAtUtc > now.AddSeconds(30),
                $"Open World (20212) kill must queue 35s respawn, got RespawningNpcs={session.RespawningNpcs.Count}");
            Assert(session.Experience >= 1028, $"Expected Experience >= 1028, got {session.Experience}");
            Assert(session.Level == 2, $"Expected Level-up 1 -> 2 via levels.json, got Level={session.Level}");
            Assert(session.TutorialStage == 0, $"Open World (20212) kill must NOT trigger TutorialDirector stages, got {session.TutorialStage}");
        });

        await RunTestAsync("21. Open World (20212) NPC Respawn Reset, Dead-Player Regen Guard & Safe-Place Revive", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var aoiGrid = new AoiGrid(worldOptions);
            var sessions = new WorldSessionRegistry();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var sim = new WorldSimulationEngine(NullLogger<WorldSimulationEngine>.Instance, worldOptions, cmdChannel, aoiGrid, sessions, embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000001UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                CurrentHp = 0,
                MaxHp = 5562,
                LastDamageTakenUtc = DateTimeOffset.UtcNow.AddSeconds(-10),
                X = -466434.72f,
                Y = 569385.0f,
                Z = -50012.0f,
                HasPlaintextPosition = true
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            DateTimeOffset now = DateTimeOffset.UtcNow;

            var deadNpc = new NpcRuntimeState
            {
                EntityId = 26900099UL,
                NpcTemplateId = 2010057,
                MaxHp = 100,
                CurrentHp = 0,
                HasDiedOnce = true,
                AiState = NpcAiState.Chase,
                RespawnAtUtc = now.AddSeconds(-1),
                HomeX = -466200.0f,
                HomeY = 569385.0f,
                HomeZ = -50012.0f
            };
            session.RespawningNpcs.Add(deadNpc);

            MethodInfo stepRespawns = typeof(WorldSimulationEngine).GetMethod("StepSessionRespawns", BindingFlags.Instance | BindingFlags.NonPublic)!;
            stepRespawns.Invoke(sim, [session, outbound.Writer, now]);
            MethodInfo stepRegen = typeof(WorldSimulationEngine).GetMethod("StepSessionVitalsRegen", BindingFlags.Static | BindingFlags.NonPublic)!;
            stepRegen.Invoke(null, [session, outbound.Writer, now]);

            IReadOnlyList<RawPacketFrame> tickFrames = DrainUnpacked(outbound);
            Assert(!deadNpc.HasDiedOnce && deadNpc.CurrentHp == deadNpc.MaxHp && deadNpc.AiState == NpcAiState.Idle,
                "Respawned NPC must reset HasDiedOnce=false, CurrentHp=MaxHp, and AiState=Idle");
            Assert(session.SpawnedNpcs.ContainsKey(deadNpc.EntityId) && session.RespawningNpcs.Count == 0,
                "Respawned NPC must move from RespawningNpcs back into SpawnedNpcs");
            Assert(tickFrames.Any(f => f.Opcode == WorldOpcodes.ZoneNpcSpawnNotifyS2C),
                "StepSessionRespawns must emit ZoneNpcSpawnNotifyS2C (0x12346F68)");
            Assert(session.CurrentHp == 0 && !session.IsAlive,
                "Dead player (CurrentHp == 0) must not regenerate HP while dead");

            await router.RespawnAtSafePlaceAsync(session, outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> reviveFrames = DrainUnpacked(outbound);
            Assert(session.CurrentHp == session.MaxHp && session.IsAlive,
                $"RespawnAtSafePlaceAsync must restore full HP, got {session.CurrentHp}/{session.MaxHp}");
            Assert(reviveFrames.Any(f => f.Opcode == WorldOpcodes.ZonePlayerStatsUpdateS2C) &&
                   reviveFrames.Any(f => f.Opcode == WorldOpcodes.ZoneMapEnterNotifyS2C),
                "RespawnAtSafePlaceAsync must emit ZonePlayerStatsUpdateS2C and ZoneMapEnterNotifyS2C");
        });

        await RunTestAsync("22. Open World (20212) Loot-to-Inventory Persistence & Abnormals Runtime", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            var itemByNameKey = catalog.Items.Values
                .Where(i => !string.IsNullOrWhiteSpace(i.NameKey))
                .GroupBy(i => i.NameKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            LootTemplateRecord? matchedLoot = null;
            ItemTemplateEntity? expectedItem = null;
            foreach (LootTemplateRecord l in embeddedRepo.Loot.Values)
            {
                string key = !string.IsNullOrWhiteSpace(l.ItemKey) ? l.ItemKey : l.NameKey;
                if (!string.IsNullOrWhiteSpace(key) && itemByNameKey.TryGetValue(key, out ItemTemplateEntity? item))
                {
                    matchedLoot = l;
                    expectedItem = item;
                    break;
                }
            }

            Assert(matchedLoot is not null && expectedItem is not null, "Embedded catalog must contain at least one loot->item match");
            Assert(embeddedRepo.Abnormals.Count > 0, "Embedded catalog must contain abnormals.json records");

            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var aoiGrid = new AoiGrid(worldOptions);
            var sessions = new WorldSessionRegistry();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var sim = new WorldSimulationEngine(NullLogger<WorldSimulationEngine>.Instance, worldOptions, cmdChannel, aoiGrid, sessions, embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000002UL,
                CharacterId = (ulong)charRepo.Character.CharacterId,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                X = -466434.72f,
                Y = 569385.0f,
                Z = -50012.0f,
                HasPlaintextPosition = true
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            // Spawn open-world NPC whose templateId matches matchedLoot.LootId, kill it, and verify loot grant + dirty slot
            var targetNpc = new NpcRuntimeState
            {
                EntityId = 880000001UL,
                NpcTemplateId = matchedLoot!.LootId,
                CurrentHp = 100,
                MaxHp = 100,
                Level = 3,
                X = session.X + 100f,
                Y = session.Y,
                Z = session.Z,
                HomeX = session.X + 100f,
                HomeY = session.Y,
                HomeZ = session.Z,
                IsHostile = true
            };
            session.SpawnedNpcs[targetNpc.EntityId] = targetNpc;
            session.PendingPlayerHits.Add(new PendingPlayerSkillImpact
            {
                ExecSyncDueAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1),
                DueAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1),
                TargetEntityId = targetNpc.EntityId,
                CastSequence = 1,
                ActionSlot3 = 1,
                SkillHash = 1912351328u,
                EffectId = 1u,
                RawDamage = 500,
                HitTimeMs = 100,
                ReactionFlags = 0,
                CooldownFeatureId = 120,
                IsFinalHitOfCast = true
            });

            InvokeStepPendingPlayerHits(sim, session, outbound.Writer, DateTimeOffset.UtcNow);
            Assert(session.Inventory.Any(i => i.ItemTemplateId == expectedItem!.ItemId),
                $"Open-world kill must grant loot ItemId={expectedItem!.ItemId} into session.Inventory");
            Assert(session.DirtyInventorySlots.Count > 0, "Granted loot must mark DirtyInventorySlots");

            // Disconnect must flush dirty inventory slots to ICharacterRepository
            bool keepAlive = await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneDisconnectNotifyC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            Assert(!keepAlive, "ZoneDisconnectNotifyC2S must close session");
            Assert(charRepo.SavedInventoryItems.Any(s => s.ItemTemplateId == expectedItem!.ItemId),
                $"Disconnect must persist granted loot ItemId={expectedItem!.ItemId} via UpsertInventoryItemAsync");

            // Abnormals runtime: apply authentic abnormal twice, check stack cap + disable flags, then expire via StepSessionAbnormals
            AbnormalTemplateRecord abn = embeddedRepo.Abnormals.Values.First(a => a.DisablesMove || a.DisablesAttack || a.DisablesDefense);
            DateTimeOffset t0 = DateTimeOffset.UtcNow;
            ActiveAbnormalState first = session.ApplyAbnormal(abn, 5000, t0);
            ActiveAbnormalState second = session.ApplyAbnormal(abn, 5000, t0.AddMilliseconds(500));
            Assert(second.Stacks == Math.Min(Math.Max(1, abn.StackCap), 2),
                $"Abnormal stacks must respect StackCap={abn.StackCap}, got {second.Stacks}");
            Assert(session.HasMoveDisableAbnormal == abn.DisablesMove &&
                   session.HasAttackDisableAbnormal == abn.DisablesAttack &&
                   session.HasDefenseDisableAbnormal == abn.DisablesDefense,
                "Abnormal disable flags must match template record");
            int expired = WorldSimulationEngine.StepSessionAbnormals(session, t0.AddSeconds(10));
            Assert(expired == 1 && session.ActiveAbnormals.Count == 0,
                $"StepSessionAbnormals must expire abnormal after duration (expired={expired}, remaining={session.ActiveAbnormals.Count})");
        });

        await RunTestAsync("23. Open World (20212) Vendor Shop Buy/Sell & Kastleton Quest Kill-Completion Loop", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            ShopTemplateRecord? matchedShop = null;
            ItemTemplateEntity? shopItem = null;
            foreach (ShopTemplateRecord s in embeddedRepo.Shops.Values)
            {
                ItemTemplateEntity? item = LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveShopItemTemplate(embeddedRepo, s);
                if (item is not null)
                {
                    matchedShop = s;
                    shopItem = item;
                    break;
                }
            }
            Assert(matchedShop is not null && shopItem is not null, "Embedded catalog must contain at least one shop->item match");

            QuestTemplateEntity? castlerQuest = catalog.Quests.Values.FirstOrDefault(
                q => q.NameKey.Contains("Castler", StringComparison.OrdinalIgnoreCase));
            Assert(castlerQuest is not null, "Embedded catalog must contain a Kastleton (Castler) quest");

            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var aoiGrid = new AoiGrid(worldOptions);
            var sessions = new WorldSessionRegistry();
            var sim = new WorldSimulationEngine(NullLogger<WorldSimulationEngine>.Instance, worldOptions, cmdChannel, aoiGrid, sessions, embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000003UL,
                CharacterId = (ulong)charRepo.Character.CharacterId,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                X = -466434.72f,
                Y = 569385.0f,
                Z = -50012.0f,
                HasPlaintextPosition = true
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            long startSollant = session.Sollant;
            var buyRes = LibertyCore.World.OpenWorld.OpenWorldRpgService.TryBuyShopItem(session, embeddedRepo, matchedShop!.ShopId, quantity: 2);
            Assert(buyRes.Ok && session.Sollant < startSollant, $"TryBuyShopItem must succeed and deduct Sollant: {buyRes.Message}");
            Assert(session.Inventory.Any(i => i.ItemTemplateId == shopItem!.ItemId && i.Quantity == 2),
                "Purchased item must be added to session.Inventory");
            Assert(session.DirtyInventorySlots.Contains(buyRes.BagSlot), "Purchased bag slot must be marked dirty");

            long afterBuySollant = session.Sollant;
            var sellRes = LibertyCore.World.OpenWorld.OpenWorldRpgService.TrySellInventorySlot(session, buyRes.BagSlot, quantity: 1);
            Assert(sellRes.Ok && session.Sollant > afterBuySollant, $"TrySellInventorySlot must credit Sollant: {sellRes.Message}");
            Assert(session.Inventory.First(i => i.BagSlot == buyRes.BagSlot).Quantity == 1, "Selling 1 of 2 must leave Quantity=1");

            var accRes = LibertyCore.World.OpenWorld.OpenWorldRpgService.AcceptQuest(session, embeddedRepo, castlerQuest!.QuestId, goal: 1, outbound.Writer);
            Assert(accRes.Ok && session.ActiveQuests.ContainsKey(castlerQuest.QuestId), $"AcceptQuest failed: {accRes.Message}");
            IReadOnlyList<RawPacketFrame> accFrames = DrainUnpacked(outbound);
            Assert(accFrames.Any(f => f.Opcode == WorldOpcodes.ZoneQuestObjectiveProgressS2C),
                "AcceptQuest must emit ZoneQuestObjectiveProgressS2C");

            // Kill an open-world NPC -> must auto-complete the active quest and grant XP + Sollant
            var targetNpc = new NpcRuntimeState
            {
                EntityId = 880000002UL,
                NpcTemplateId = 2010057,
                CurrentHp = 100,
                MaxHp = 100,
                Level = 2,
                X = session.X + 100f,
                Y = session.Y,
                Z = session.Z,
                HomeX = session.X + 100f,
                HomeY = session.Y,
                HomeZ = session.Z,
                IsHostile = true
            };
            session.SpawnedNpcs[targetNpc.EntityId] = targetNpc;
            session.PendingPlayerHits.Add(new PendingPlayerSkillImpact
            {
                ExecSyncDueAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1),
                DueAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1),
                TargetEntityId = targetNpc.EntityId,
                CastSequence = 1,
                ActionSlot3 = 1,
                SkillHash = 1912351328u,
                EffectId = 1u,
                RawDamage = 500,
                HitTimeMs = 100,
                ReactionFlags = 0,
                CooldownFeatureId = 120,
                IsFinalHitOfCast = true
            });

            long expBeforeKill = session.Experience;
            long sollantBeforeKill = session.Sollant;
            InvokeStepPendingPlayerHits(sim, session, outbound.Writer, DateTimeOffset.UtcNow);
            IReadOnlyList<RawPacketFrame> killFrames = DrainUnpacked(outbound);

            Assert(session.ActiveQuests[castlerQuest.QuestId].Completed, "Open-world kill must complete active 1-kill quest");
            Assert(session.Experience > expBeforeKill && session.Sollant > sollantBeforeKill,
                "Quest completion on kill must award XP and Sollant");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneQuestObjectiveDoneS2C),
                "Quest completion must emit ZoneQuestObjectiveDoneS2C");
        });

        await RunTestAsync("24. Open World (20212) Crafting (crafts.json -> items.json) & Kastleton Town Hub NPCs", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            CraftRecipeRecord? matchedCraft = null;
            ItemTemplateEntity? craftItem = null;
            foreach (CraftRecipeRecord c in embeddedRepo.Crafts.Values)
            {
                ItemTemplateEntity? item = LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveCraftResultItem(embeddedRepo, c);
                if (item is not null)
                {
                    matchedCraft = c;
                    craftItem = item;
                    break;
                }
            }
            Assert(matchedCraft is not null && craftItem is not null, "Embedded catalog must contain at least one craft->item match");

            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000004UL,
                CharacterId = (ulong)charRepo.Character.CharacterId,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                X = -466434.72f,
                Y = 569385.0f,
                Z = -50012.0f,
                HasPlaintextPosition = true
            };

            long startSollant = session.Sollant;
            var craftRes = LibertyCore.World.OpenWorld.OpenWorldRpgService.TryCraftRecipe(session, embeddedRepo, matchedCraft!.CraftId, count: 1);
            Assert(craftRes.Ok && session.Sollant < startSollant, $"TryCraftRecipe failed: {craftRes.Message}");
            Assert(session.Inventory.Any(i => i.ItemTemplateId == craftItem!.ItemId), "Crafted item must be in session.Inventory");
            Assert(session.DirtyInventorySlots.Contains(craftRes.BagSlot), "Crafted bag slot must be marked dirty");

            int[] townIds = [2010063, 2010064, 2010045, 2010071];
            foreach (int tid in townIds)
            {
                Assert(catalog.Npcs.ContainsKey(tid), $"Missing authentic Kastleton FD_CT_ NPC template {tid} in npcs.json");
                NpcRuntimeState? spawned = await router.SpawnCatalogNpcAsync(
                    session, tid, session.X + 200f, session.Y, session.Z, hostileOverride: false, outbound.Writer, CancellationToken.None);
                Assert(spawned is not null && !spawned.IsHostile && spawned.NpcTemplateId == tid, $"Town NPC {tid} must spawn non-hostile");
            }
            DrainUnpacked(outbound);
        });

        await RunTestAsync("25. Open World (20212) Achievements (achievements.json) & Social Actions (social.json)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            Assert(embeddedRepo.Achievements.Count > 0 && embeddedRepo.Social.Count > 0,
                "Embedded catalog must contain achievements.json and social.json records");

            AchievementTemplateRecord achv = embeddedRepo.Achievements.Values.First();
            SocialTemplateRecord soc = embeddedRepo.Social.Values.First();

            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000005UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true
            };

            long startExp = session.Experience;
            long startSollant = session.Sollant;
            var achvRes = LibertyCore.World.OpenWorld.OpenWorldRpgService.AdvanceAchievement(
                session, embeddedRepo, achv.AchievementId, Math.Max(1, achv.GoalPoint));
            Assert(achvRes.Ok && achvRes.Completed, $"Achievement must complete: {achvRes.Message}");
            Assert(session.Experience > startExp && session.Sollant > startSollant,
                "Achievement completion must award XP and Sollant");

            DateTimeOffset now = DateTimeOffset.UtcNow;
            var socRes = LibertyCore.World.OpenWorld.OpenWorldRpgService.TriggerSocialAction(session, embeddedRepo, soc.SocialId, now);
            Assert(socRes.Ok && session.LastSocialActionId == soc.SocialId && session.LastSocialActionUtc == now,
                $"Social action trigger failed: {socRes.Message}");
        });

        await RunTestAsync("26. Open World (20212) Nearest Waypoint Revive & ESC Escape (Kastleton -> LA_CastlerTown)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            // 1. Dead player near Kastleton revives at LA_CastlerTown (-466434.72, 569385.0, -50012.0), not Whispering Island
            var kastletonSession = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000006UL,
                CharacterId = (ulong)charRepo.Character.CharacterId,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                CurrentHp = 0,
                MaxHp = 5562,
                X = -466000.0f,
                Y = 569000.0f,
                Z = -50012.0f,
                HasPlaintextPosition = true
            };
            await router.RespawnAtSafePlaceAsync(kastletonSession, outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(MathF.Abs(kastletonSession.X - (-466434.72f)) < 1.0f &&
                   MathF.Abs(kastletonSession.AnchorX - (-466434.72f)) < 1.0f &&
                   kastletonSession.CurrentHp == kastletonSession.MaxHp,
                $"Kastleton revive must warp to LA_CastlerTown (-466434.72), got X={kastletonSession.X:F2}");

            // 2. ESC -> Escape near Kastleton targets LA_CastlerTown
            await router.HandleFrameAsync(kastletonSession, new RawPacketFrame(WorldOpcodes.ZoneEscapeRequestC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(MathF.Abs(kastletonSession.PendingEscapeDestX - (-466434.72f)) < 1.0f,
                $"Kastleton Escape must target LA_CastlerTown (-466434.72), got {kastletonSession.PendingEscapeDestX:F2}");

            // 3. Dead player near Whispering Island still revives at Whispering Island
            var whispSession = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000007UL,
                CharacterId = (ulong)charRepo.Character.CharacterId,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                CurrentHp = 0,
                MaxHp = 5562,
                X = -881000.0f,
                Y = 617000.0f,
                Z = -43119.0f,
                HasPlaintextPosition = true
            };
            await router.RespawnAtSafePlaceAsync(whispSession, outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(whispSession.X < -800000.0f,
                $"Whispering Island revive must stay near Whispering Island, got X={whispSession.X:F2}");
        });

        await RunTestAsync("27. Open World (20212) Dual-Weapon Equip (10 Weapon Categories) & Blackhowl Plains Wolf Camp", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            var weaponCategories = catalog.Items.Values
                .Where(i => !string.IsNullOrWhiteSpace(i.WeaponType))
                .Select(i => i.WeaponType)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert(weaponCategories.Count >= 6 &&
                   weaponCategories.Contains("Dagger") &&
                   weaponCategories.Contains("Staff") &&
                   weaponCategories.Contains("Spear") &&
                   weaponCategories.Contains("Crossbow") &&
                   weaponCategories.Contains("Wand") &&
                   weaponCategories.Contains("Sword"),
                $"Expected inferred weapon categories in items.json, got: {string.Join(", ", weaponCategories)}");

            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            ItemTemplateEntity daggerItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Dagger", StringComparison.OrdinalIgnoreCase));

            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000008UL,
                CharacterId = (ulong)charRepo.Character.CharacterId,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                X = -460778.1f,
                Y = 512259.3f,
                Z = -48148.8f,
                HasPlaintextPosition = true
            };

            var r0 = LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 0, staffItem.ItemId);
            var r1 = LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 1, daggerItem.ItemId);
            Assert(r0.Ok && r1.Ok, $"TryEquipWeapon failed: {r0.Message} / {r1.Message}");
            Assert(equipHandler.ResolveEquippedWeaponCategory(session, 0) == "Staff" &&
                   equipHandler.ResolveEquippedWeaponCategory(session, 1) == "Dagger",
                "ResolveEquippedWeaponCategory must return Staff (slot 0) and Dagger (slot 1)");

            int[] wolfIds = [1000022, 1000023, 1000024, 1000050];
            foreach (int wid in wolfIds)
            {
                Assert(catalog.Npcs.ContainsKey(wid), $"Missing authentic wolf template {wid} in npcs.json");
                NpcRuntimeState? wolf = await router.SpawnCatalogNpcAsync(
                    session, wid, session.X + 200f, session.Y, session.Z, hostileOverride: true, outbound.Writer, CancellationToken.None);
                Assert(wolf is not null && wolf.IsHostile && wolf.NpcTemplateId == wid, $"Wolf {wid} must spawn hostile");
            }
            DrainUnpacked(outbound);
        });

        await RunTestAsync("28. Open World (20212) Dynamic Dual-Weapon Slot Resolution (Staff+Dagger, Spear+Greatsword)", () =>
        {
            Assert(LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType("Staff", "Staff", "Dagger", 1) == 0,
                "Staff equipped in Slot 0 must resolve to Slot 0");
            Assert(LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType("Dagger", "Staff", "Dagger", 0) == 1,
                "Dagger equipped in Slot 1 must resolve to Slot 1");
            Assert(LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType("Greatsword", "Spear", "Greatsword", 0) == 1,
                "Greatsword equipped in Slot 1 must resolve to Slot 1");
            Assert(LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType("Spear", "Spear", "Greatsword", 1) == 0,
                "Spear equipped in Slot 0 must resolve to Slot 0");
            return Task.CompletedTask;
        });

        await RunTestAsync("29. Open World (20212) Custom Dual-Weapon ZoneEntry Serialization (SlotIndex 0 & 2)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            ItemTemplateEntity daggerItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Dagger", StringComparison.OrdinalIgnoreCase));

            var charRepo = new InMemoryCharacterRepository();
            charRepo.Character.ZoneId = (int)WorldPacketRouter.OpenWorldZoneId;
            charRepo.Character.PosX = -466434.72f;
            charRepo.Character.PosY = 569385.0f;
            charRepo.Character.PosZ = -50012.0f;
            charRepo.Character.EquipmentItems =
            [
                new CharacterEquipmentEntity { CharacterId = charRepo.Character.CharacterId, EquipSlot = 7, ItemTemplateId = staffItem.ItemId, ItemGuid = 900001L },
                new CharacterEquipmentEntity { CharacterId = charRepo.Character.CharacterId, EquipSlot = 8, ItemTemplateId = daggerItem.ItemId, ItemGuid = 900002L }
            ];

            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003);

            byte[] enterReq = new ZoneEnterRequest
            {
                SessionLabel = "RelogDualWeapon",
                Ticket = new GateWorldTransferTicket { TransferTicket = "relog-dual" }
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> frames = DrainUnpacked(outbound);
            RawPacketFrame loadFrame = frames.First(f => f.Opcode == WorldOpcodes.ZonePlayerLoadResponseS2C);
            ZonePlayerLoadResponse load = ZonePlayerLoadResponse.Parser.ParseFrom(loadFrame.Payload.Span);

            Assert(load.GearItems.Any(g => g.ItemTemplateId == staffItem.ItemId && g.SlotIndex == 0),
                "Custom Staff in EquipSlot 7 must serialize with SlotIndex=0 on ZoneEntry");
            Assert(load.GearItems.Any(g => g.ItemTemplateId == daggerItem.ItemId && g.SlotIndex == 2),
                "Custom Dagger in EquipSlot 8 must serialize with SlotIndex=2 on ZoneEntry");
        });

        await RunTestAsync("30. Open World (20212) Kastleton Town NPC Role Resolution (Vendor/Storage/Crafter/QuestGiver)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            Assert(LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveNpcRole(catalog.Npcs[2010063].NameKey) == "Vendor", "2010063 must be Vendor");
            Assert(LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveNpcRole(catalog.Npcs[2010064].NameKey) == "Storage", "2010064 must be Storage");
            Assert(LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveNpcRole(catalog.Npcs[2010045].NameKey) == "Crafter", "2010045 must be Crafter");
            Assert(LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveNpcRole(catalog.Npcs[2010071].NameKey) == "QuestGiver", "2010071 must be QuestGiver");
        });

        await RunTestAsync("31. Open World (20212) Equipped Weapon Damage Types (Magic/Ranged/Melee) & Morph Catalog", async () =>
        {
            Assert(CombatDamageCalculator.InferDamageType("Staff", 0) == DamageType.Magic, "Staff must be Magic");
            Assert(CombatDamageCalculator.InferDamageType("Wand", 1) == DamageType.Magic, "Wand must be Magic");
            Assert(CombatDamageCalculator.InferDamageType("Orb", 0) == DamageType.Magic, "Orb must be Magic");
            Assert(CombatDamageCalculator.InferDamageType("Longbow", 1) == DamageType.Ranged, "Longbow must be Ranged");
            Assert(CombatDamageCalculator.InferDamageType("Crossbow", 0) == DamageType.Ranged, "Crossbow must be Ranged");
            Assert(CombatDamageCalculator.InferDamageType("Greatsword", 0) == DamageType.Melee, "Greatsword must be Melee");
            Assert(CombatDamageCalculator.InferDamageType("Dagger", 1) == DamageType.Melee, "Dagger must be Melee");
            Assert(CombatDamageCalculator.InferDamageType("Spear", 0) == DamageType.Melee, "Spear must be Melee");
            Assert(CombatDamageCalculator.InferDamageType("Sword", 0) == DamageType.Melee, "Sword must be Melee");
            Assert(CombatDamageCalculator.InferDamageType("Gauntlet", 1) == DamageType.Melee, "Gauntlet must be Melee");

            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            Assert(embeddedRepo.Morphs.Count > 100 && embeddedRepo.Morphs.Values.All(m => m.MorphId > 0),
                $"Expected >100 authentic morphs in morphs.json, got {embeddedRepo.Morphs.Count}");
        });

        await RunTestAsync("32. Open World (20212) Dynamic 10-Weapon SkillBar (0x12346878) from skill_sets.json (Staff+Dagger)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            ItemTemplateEntity daggerItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Dagger", StringComparison.OrdinalIgnoreCase));

            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(
                NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, embeddedRepo);
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000009UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveWeaponSlot = 0
            };

            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 0, staffItem.ItemId);
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 1, daggerItem.ItemId);

            ZoneActiveSkillBarNotify bar0 = equipHandler.BuildActiveSkillBar(session, unlockAll: true, hotbarOnly: true);
            Assert(bar0.Entries.Count >= 6 && bar0.Entries[0].SkillId == 1895887488u && bar0.Entries[0].UnknownField3 == 1,
                $"Slot 0 Staff kPrimeSkill must be 1895887488u at index 0, got {(bar0.Entries.Count > 0 ? bar0.Entries[0].SkillId : 0u)}");
            Assert(bar0.Entries.All(e => e.SkillId != 1897506892u),
                "Dynamic Staff+Dagger bar must not include hardcoded GreatswordAutoBaseId");
            Assert(bar0.Entries.Any(e => e.UnknownField6 == 0) && bar0.Entries.Any(e => e.UnknownField6 == 6),
                "Dynamic bar must have active skills unlocked (0) and inactive weapon skills locked (6)");

            session.ActiveWeaponSlot = 1;
            ZoneActiveSkillBarNotify bar1 = equipHandler.BuildActiveSkillBar(session, unlockAll: true, hotbarOnly: true);
            Assert(bar1.Entries.Count >= 6 && bar1.Entries[0].SkillId == 1895130772u && bar1.Entries[0].UnknownField3 == 1,
                $"Slot 1 Dagger kPrimeSkill must be 1895130772u at index 0, got {(bar1.Entries.Count > 0 ? bar1.Entries[0].SkillId : 0u)}");
        });

        await RunTestAsync("33. Open World (20212) Dynamic Weapon Combat Casts (Staff LMB 1895887488u & Dagger LMB 1895130772u)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            ItemTemplateEntity daggerItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Dagger", StringComparison.OrdinalIgnoreCase));

            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000010UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                X = -460778.1f,
                Y = 512259.3f,
                Z = -48148.8f,
                HasPlaintextPosition = true,
                ActiveWeaponSlot = 0
            };

            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 0, staffItem.ItemId);
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 1, daggerItem.ItemId);
            NpcRuntimeState? wolf = await router.SpawnCatalogNpcAsync(
                session, 1000022, session.X + 200f, session.Y, session.Z, hostileOverride: true, outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            session.CurrentTargetEntityId = wolf!.EntityId;

            uint staffBase = 1895887488u;
            uint staffCastVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, staffBase);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(staffBase, staffCastVariant)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> staffFrames = DrainUnpacked(outbound);
            RawPacketFrame staffCombat = staffFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C);
            uint staffExpected = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, 1895887488u);
            Assert(ZoneEntityCombatStateNotify.Parser.ParseFrom(staffCombat.Payload.Span).StateHash == staffExpected && staffExpected == 1896723514u,
                $"Slot 0 Staff LMB must emit cast variant StateHash=1896723514u, got {ZoneEntityCombatStateNotify.Parser.ParseFrom(staffCombat.Payload.Span).StateHash}");

            session.ActiveWeaponSlot = 1;
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;
            uint daggerBase = 1895130772u;
            uint daggerCastVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, daggerBase);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(daggerBase, daggerCastVariant)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> daggerFrames = DrainUnpacked(outbound);
            RawPacketFrame daggerCombat = daggerFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C);
            uint daggerExpected = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, 1895130772u);
            Assert(ZoneEntityCombatStateNotify.Parser.ParseFrom(daggerCombat.Payload.Span).StateHash == daggerExpected,
                $"Slot 1 Dagger LMB must emit cast variant StateHash={daggerExpected}, got {ZoneEntityCombatStateNotify.Parser.ParseFrom(daggerCombat.Payload.Span).StateHash}");
        });

        await RunTestAsync("34. Open World (20212) Dynamic 10-Weapon Hotbar 1-4 Cycling & Q-Block (Staff+Dagger)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            ItemTemplateEntity daggerItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Dagger", StringComparison.OrdinalIgnoreCase));

            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(
                NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, embeddedRepo);
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo, equipmentHandler: equipHandler);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000011UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                X = -460778.1f,
                Y = 512259.3f,
                Z = -48148.8f,
                HasPlaintextPosition = true,
                ActiveWeaponSlot = 0
            };

            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 0, staffItem.ItemId);
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 1, daggerItem.ItemId);
            NpcRuntimeState? wolf = await router.SpawnCatalogNpcAsync(
                session, 1000022, session.X + 200f, session.Y, session.Z, hostileOverride: true, outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            session.CurrentTargetEntityId = wolf!.EntityId;

            // Cast Slot 0 (Staff) hotbar slash (real 0x12344473 payload: base SkillSet hash + cast variant hash)
            (_, List<uint> staffButtons, _) = equipHandler.ResolveWeaponHotbarFromCatalog("Staff");
            uint staffCastBase = staffButtons[0];
            uint staffHotbarVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, staffCastBase);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(staffCastBase, staffHotbarVariant)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> hotbarFrames = DrainUnpacked(outbound);
            RawPacketFrame hotbarCombat = hotbarFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C);
            uint hotbarHash = ZoneEntityCombatStateNotify.Parser.ParseFrom(hotbarCombat.Payload.Span).StateHash;
            uint[] staffButtonVariants = staffButtons
                .Select(b => LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, b))
                .ToArray();
            Assert(staffButtonVariants.Contains(hotbarHash), $"Slot 0 Staff hotbar cast must emit a Weapon_Staff button variant hash ({string.Join(",", staffButtonVariants)}), got {hotbarHash}");

            // Switch to Slot 1 (Dagger) and cast 66B Q-Block -> must keep ActiveWeaponSlot == 1 and emit Dagger defense variant
            session.ActiveWeaponSlot = 1;
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;
            (_, _, uint daggerDefId) = equipHandler.ResolveWeaponHotbarFromCatalog("Dagger");
            uint daggerDefVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, daggerDefId);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(daggerDefId, daggerDefVariant)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> blockFrames = DrainUnpacked(outbound);
            RawPacketFrame blockCombat = blockFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C);
            uint blockHash = ZoneEntityCombatStateNotify.Parser.ParseFrom(blockCombat.Payload.Span).StateHash;
            Assert(session.ActiveWeaponSlot == 1 && blockHash == daggerDefVariant,
                $"Slot 1 Dagger Q-Block must stay on Slot 1 and emit defense variant {daggerDefVariant}, got slot={session.ActiveWeaponSlot} hash={blockHash}");
        });

        await RunTestAsync("35. Open World (20212) Clean Swap (No Tutorial Modal), All-Weapon Cast Complete & Hub Auto-Population", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);

            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, embeddedRepo);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);

            // 1. EmitWeaponSwapBatch in Zone 20212 must omit ZoneTutorialStepEndNotifyS2C; Zone 20202 must keep it
            var owSession = new WorldSessionState(Guid.NewGuid(), 11020)
            {
                EntityId = 20000010UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                X = WorldPacketRouter.KastletonTownHubCenter.X,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                HasPlaintextPosition = true
            };
            var owOut = Channel.CreateUnbounded<RawPacketFrame>();
            equipHandler.EmitWeaponSwapBatch(owSession, 1, owOut.Writer, DateTimeOffset.UtcNow);
            IReadOnlyList<RawPacketFrame> owSwapFrames = DrainUnpacked(owOut);
            Assert(!owSwapFrames.Any(f => f.Opcode == WorldOpcodes.ZoneTutorialStepEndNotifyS2C),
                "Open World (20212) weapon swap must not emit ZoneTutorialStepEndNotifyS2C");

            var tutSession = new WorldSessionState(Guid.NewGuid(), 11021)
            {
                EntityId = 20000011UL,
                ZoneId = WorldPacketRouter.TutorialZoneId,
                CutsceneCompleted = true
            };
            var tutOut = Channel.CreateUnbounded<RawPacketFrame>();
            equipHandler.EmitWeaponSwapBatch(tutSession, 1, tutOut.Writer, DateTimeOffset.UtcNow);
            IReadOnlyList<RawPacketFrame> tutSwapFrames = DrainUnpacked(tutOut);
            Assert(tutSwapFrames.Any(f => f.Opcode == WorldOpcodes.ZoneTutorialStepEndNotifyS2C),
                "Tutorial (20202) weapon swap must still emit ZoneTutorialStepEndNotifyS2C");

            // 2. ResolveActivePrimeSkillId + EmitCastCompletePackets must end Staff's PrimeSkillId in Zone 20212
            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(owSession, embeddedRepo, 0, staffItem.ItemId);
            owSession.ActiveWeaponSlot = 0;
            uint staffPrimeId = LibertyCore.World.Handlers.EquipmentAndWeaponHandler.ResolveActivePrimeSkillId(owSession, embeddedRepo);
            Assert(staffPrimeId != 0u, "ResolveActivePrimeSkillId must resolve non-zero Staff PrimeSkillId");
            LibertyCore.World.Handlers.CombatAndSkillEngine.EmitCastCompletePackets(owSession, owOut.Writer, extraAutoBaseId: staffPrimeId);
            IReadOnlyList<RawPacketFrame> castEndFrames = DrainUnpacked(owOut);
            var endedHashes = castEndFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneSkillInstanceEndNotifyS2C)
                .Select(f => ZoneSkillInstanceEndNotify.Parser.ParseFrom(f.Payload.Span).InstanceHash)
                .ToHashSet();
            Assert(endedHashes.Contains(staffPrimeId),
                $"EmitCastCompletePackets must emit ZoneSkillInstanceEndNotifyS2C for Staff PrimeSkillId {staffPrimeId}");

            // 3. HandleMapLoadedAckAsync at Kastleton auto-spawns all 4 non-hostile FD_CT_ NPCs
            await router.HandleFrameAsync(owSession, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), owOut.Writer, CancellationToken.None);
            DrainUnpacked(owOut);
            await router.HandleFrameAsync(owSession, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), owOut.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> kastletonLoadFrames = DrainUnpacked(owOut);
            int[] expectedTownIds = [2010063, 2010064, 2010045, 2010071];
            foreach (int townNpcId in expectedTownIds)
            {
                NpcRuntimeState? found = owSession.SpawnedNpcs.Values.FirstOrDefault(n => n.NpcTemplateId == townNpcId);
                Assert(found is not null && !found.IsHostile,
                    $"Kastleton map load must auto-spawn non-hostile NPC {townNpcId}");
            }
            Assert(kastletonLoadFrames.Any(f => f.Opcode == WorldOpcodes.ZoneNpcSpawnNotifyS2C),
                "Kastleton map load must emit ZoneNpcSpawnNotifyS2C frames");

            // 4. HandleMapLoadedAckAsync at Blackhowl Plains auto-spawns all 4 hostile wolves
            var wolfSession = new WorldSessionState(Guid.NewGuid(), 11022)
            {
                EntityId = 20000012UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                X = WorldPacketRouter.BlackhowlWolfCampCenter.X,
                Y = WorldPacketRouter.BlackhowlWolfCampCenter.Y,
                Z = WorldPacketRouter.BlackhowlWolfCampCenter.Z,
                HasPlaintextPosition = true
            };
            var wolfOut = Channel.CreateUnbounded<RawPacketFrame>();
            await router.HandleFrameAsync(wolfSession, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), wolfOut.Writer, CancellationToken.None);
            await router.HandleFrameAsync(wolfSession, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), wolfOut.Writer, CancellationToken.None);
            DrainUnpacked(wolfOut);
            int[] expectedWolfIds = [1000022, 1000023, 1000024, 1000050];
            foreach (int wolfId in expectedWolfIds)
            {
                NpcRuntimeState? found = wolfSession.SpawnedNpcs.Values.FirstOrDefault(n => n.NpcTemplateId == wolfId);
                Assert(found is not null && found.IsHostile,
                    $"Blackhowl Plains map load must auto-spawn hostile wolf {wolfId}");
            }
        });

        await RunTestAsync("36. Open World (20212) Nav-Coverage Dash/Kite Fix, CharSelect Save, Morph Preserve & Same-Zone Hub Auto-Spawn", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            FloorElevationGrid floorGrid = FloorElevationGrid.LoadFromCatalogOrDisk(embeddedRepo);

            // 1. FloorElevationGrid.HasCoverageNear distinguishes Whispering Island (covered) vs Kastleton (unmapped)
            Assert(floorGrid.HasZone(WorldPacketRouter.OpenWorldZoneId), "Zone 20212 nav grid must be loaded");
            Assert(floorGrid.HasCoverageNear(WorldPacketRouter.OpenWorldZoneId, -881256.62f, 616855.88f),
                "Whispering Island Zone 20212 nav cell must report HasCoverageNear=true");
            Assert(!floorGrid.HasCoverageNear(WorldPacketRouter.OpenWorldZoneId, WorldPacketRouter.KastletonTownHubCenter.X, WorldPacketRouter.KastletonTownHubCenter.Y),
                "Kastleton (4.1km from Whispering Island) must report HasCoverageNear=false");

            // Untargeted Precision Dash in Kastleton must travel forward (>200cm), not freeze at 0cm
            var dashSession = new WorldSessionState(Guid.NewGuid(), 11025)
            {
                EntityId = 20000015UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                X = WorldPacketRouter.KastletonTownHubCenter.X,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                AnchorX = WorldPacketRouter.KastletonTownHubCenter.X,
                AnchorY = WorldPacketRouter.KastletonTownHubCenter.Y,
                AnchorZ = WorldPacketRouter.KastletonTownHubCenter.Z,
                HasPlaintextPosition = true
            };
            var dashSpec = new ResolvedSkillExecution(
                MpCost: 0,
                StaminaCost: 0,
                MinRangeCm: 0,
                MaxRangeCm: 1200,
                CooldownMs: 6000,
                WeaponSlot: 0,
                EffectType: "Dash",
                TargetType: "Single",
                DamageMultiplier: 1.0f,
                DashDistanceCm: 1050,
                StopOffsetCm: 150,
                TimerAMs: 675);
            (float destX, float destY, _, _) = SkillExecutionEngine.ApplyDashMovement(
                dashSession,
                dashSpec,
                dashSession.X,
                dashSession.Y,
                dashSession.Z,
                heading: 0u,
                targetNpc: null,
                (_, _, _, fz) => fz,
                DateTimeOffset.UtcNow,
                floorGrid);
            float dashTravel = MathF.Sqrt(((destX - WorldPacketRouter.KastletonTownHubCenter.X) * (destX - WorldPacketRouter.KastletonTownHubCenter.X)) +
                                          ((destY - WorldPacketRouter.KastletonTownHubCenter.Y) * (destY - WorldPacketRouter.KastletonTownHubCenter.Y)));
            Assert(dashTravel > 200.0f, $"Untargeted Precision Dash in Kastleton must move >200cm, moved {dashTravel:F1}cm");

            // Kiting away from hostile Blackhowl wolf must advance Anchor (not freeze on HasZone(20212))
            float preKiteX = WorldPacketRouter.BlackhowlWolfCampCenter.X;
            float preKiteY = WorldPacketRouter.BlackhowlWolfCampCenter.Y;
            dashSession.X = preKiteX;
            dashSession.Y = preKiteY;
            dashSession.Z = WorldPacketRouter.BlackhowlWolfCampCenter.Z;
            dashSession.AnchorX = preKiteX;
            dashSession.AnchorY = preKiteY;
            dashSession.AnchorZ = WorldPacketRouter.BlackhowlWolfCampCenter.Z;
            dashSession.SpawnedNpcs[990001UL] = new NpcRuntimeState
            {
                EntityId = 990001UL,
                NpcTemplateId = 1000022,
                IsHostile = true,
                IsAggroed = true,
                CurrentHp = 1000,
                MaxHp = 1000,
                X = preKiteX + 120.0f,
                Y = preKiteY,
                Z = WorldPacketRouter.BlackhowlWolfCampCenter.Z,
                HomeX = preKiteX + 120.0f,
                HomeY = preKiteY,
                HomeZ = WorldPacketRouter.BlackhowlWolfCampCenter.Z
            };
            MethodInfo kiteMethod = typeof(WorldPacketRouter).GetMethod("AdvanceAnchorAwayFromAggroedNpc", BindingFlags.Static | BindingFlags.NonPublic)!;
            kiteMethod.Invoke(null, [dashSession, floorGrid]);
            float kiteMoved = MathF.Sqrt(((dashSession.AnchorX - preKiteX) * (dashSession.AnchorX - preKiteX)) +
                                         ((dashSession.AnchorY - preKiteY) * (dashSession.AnchorY - preKiteY)));
            Assert(kiteMoved > 100.0f, $"Kiting Blackhowl wolf must move anchor >100cm, moved {kiteMoved:F1}cm");

            // 2. ReturnToCharSelect (0x12347F60) persists Level, Experience & DirtyInventorySlots
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var saveSession = new WorldSessionState(Guid.NewGuid(), 11026)
            {
                EntityId = 20000016UL,
                CharacterId = (ulong)charRepo.Character.CharacterId,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                X = WorldPacketRouter.KastletonTownHubCenter.X,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                HasPlaintextPosition = true,
                Level = 3,
                Experience = 1234L
            };
            saveSession.GrantInventoryItem(27, 2);
            var saveOut = Channel.CreateUnbounded<RawPacketFrame>();
            await router.HandleFrameAsync(saveSession, new RawPacketFrame(WorldOpcodes.ZoneReturnToCharSelectRequestC2S, ReadOnlyMemory<byte>.Empty), saveOut.Writer, CancellationToken.None);
            DrainUnpacked(saveOut);
            Assert(charRepo.Character.Level == 3 && charRepo.Character.Experience == 1234L,
                $"ReturnToCharSelect must persist Level=3/Exp=1234, got Lv.{charRepo.Character.Level} Exp={charRepo.Character.Experience}");
            Assert(charRepo.SavedInventoryItems.Any(i => i.ItemTemplateId == 27 && i.Quantity == 2),
                "ReturnToCharSelect must flush DirtyInventorySlots to repository");

            // 3. ZoneDashMorphEquipC2S preserves custom equipped ActiveMorphId (510405) and defaults to 1000202 when unset
            saveSession.ActiveMorphId = 510405u;
            await router.HandleFrameAsync(saveSession, new RawPacketFrame(WorldOpcodes.ZoneDashMorphEquipC2S, ReadOnlyMemory<byte>.Empty), saveOut.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> morphAckFrames = DrainUnpacked(saveOut);
            uint ackedMorphId = ZoneMorphAckNotify.Parser.ParseFrom(morphAckFrames.First(f => f.Opcode == WorldOpcodes.ZoneDashMorphEquipAckS2C).Payload.Span).MorphId;
            Assert(ackedMorphId == 510405u && saveSession.ActiveMorphId == 510405u,
                $"ZoneDashMorphEquipC2S must preserve custom morph 510405, got {ackedMorphId}");

            // 4. EnsureOpenWorldHubPopulatedAsync auto-spawns 4 hostile Blackhowl wolves on same-zone arrival and is idempotent
            saveSession.X = WorldPacketRouter.BlackhowlWolfCampCenter.X;
            saveSession.Y = WorldPacketRouter.BlackhowlWolfCampCenter.Y;
            saveSession.Z = WorldPacketRouter.BlackhowlWolfCampCenter.Z;
            int spawnedFirst = await router.EnsureOpenWorldHubPopulatedAsync(saveSession, saveOut.Writer, CancellationToken.None);
            int spawnedSecond = await router.EnsureOpenWorldHubPopulatedAsync(saveSession, saveOut.Writer, CancellationToken.None);
            Assert(spawnedFirst == 4 && spawnedSecond == 0,
                $"EnsureOpenWorldHubPopulatedAsync at Blackhowl must spawn 4 then 0, got {spawnedFirst} then {spawnedSecond}");
        });

        await RunTestAsync("37. Open World (20212) Auto-Learn Equipped Weapon Skills, Morph Arming on Entry, Unstuck Waypoint & Clean Prop Interact", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, embeddedRepo);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);

            // 1. Equipping Staff + Dagger in Zone 20212 automatically learns both weapons' skill_sets.json skills
            var owSession = new WorldSessionState(Guid.NewGuid(), 11027)
            {
                EntityId = 20000017UL,
                CharacterId = (ulong)charRepo.Character.CharacterId,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                X = WorldPacketRouter.KastletonTownHubCenter.X,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                HasPlaintextPosition = true
            };
            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            ItemTemplateEntity daggerItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Dagger", StringComparison.OrdinalIgnoreCase));
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(owSession, embeddedRepo, 0, staffItem.ItemId);
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(owSession, embeddedRepo, 1, daggerItem.ItemId);
            int learned = equipHandler.EnsureEquippedWeaponSkillsLearned(owSession);
            int learnedAgain = equipHandler.EnsureEquippedWeaponSkillsLearned(owSession);
            (uint staffPrime, List<uint> staffBtns, uint staffDef) = equipHandler.ResolveWeaponHotbarFromCatalog("Staff");
            (uint daggerPrime, List<uint> daggerBtns, uint daggerDef) = equipHandler.ResolveWeaponHotbarFromCatalog("Dagger");
            ZoneSkillListNotify skillList = WorldPacketRouter.BuildSkillList(owSession);
            var listedIds = skillList.Skills.Select(sk => sk.SkillId).ToHashSet();
            Assert(learned >= 6 && learnedAgain == 0, $"EnsureEquippedWeaponSkillsLearned must learn >=6 unique skills once, got {learned} then {learnedAgain}");
            Assert(listedIds.Contains(staffPrime) && listedIds.Contains(staffDef) && staffBtns.All(listedIds.Contains),
                "ZoneSkillListNotify must contain all Staff SkillSet hashes");
            Assert(listedIds.Contains(daggerPrime) && listedIds.Contains(daggerDef) && daggerBtns.All(listedIds.Contains),
                "ZoneSkillListNotify must contain all Dagger SkillSet hashes");

            // 2. Open World (20212) MapLoadedAck arms Dash (1000202) & Glide (1000402) morphs immediately
            var owOut = Channel.CreateUnbounded<RawPacketFrame>();
            await router.HandleFrameAsync(owSession, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), owOut.Writer, CancellationToken.None);
            DrainUnpacked(owOut);
            await router.HandleFrameAsync(owSession, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), owOut.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> unlockFrames = DrainUnpacked(owOut);
            Assert(unlockFrames.Any(f => f.Opcode == WorldOpcodes.ZoneDashMorphEquipAckS2C) &&
                   unlockFrames.Any(f => f.Opcode == WorldOpcodes.ZoneGlideMorphEquipAckS2C),
                "Zone 20212 MapLoadedAck must arm Dash & Glide morphs");

            // 3. ZoneEntityWarpRequestC2S in Kastleton warps to nearest waypoint (LA_CastlerTown), not Whispering Island
            owSession.X = WorldPacketRouter.KastletonTownHubCenter.X + 400.0f;
            owSession.Y = WorldPacketRouter.KastletonTownHubCenter.Y - 300.0f;
            await router.HandleFrameAsync(owSession, new RawPacketFrame(WorldOpcodes.ZoneEntityWarpRequestC2S, ReadOnlyMemory<byte>.Empty), owOut.Writer, CancellationToken.None);
            DrainUnpacked(owOut);
            Assert(MathF.Abs(owSession.X - WorldPacketRouter.KastletonTownHubCenter.X) < 50.0f,
                $"Open-World ZoneEntityWarpRequestC2S near Kastleton must land at LA_CastlerTown, got X={owSession.X:F2}");

            // 4. ZonePropInteract3C2S in Zone 20212 must NOT emit Tutorial codex prompt or Forge prop despawn
            await router.HandleFrameAsync(owSession, new RawPacketFrame(WorldOpcodes.ZonePropInteract3C2S, ReadOnlyMemory<byte>.Empty), owOut.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> propFrames = DrainUnpacked(owOut);
            Assert(propFrames.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract3S2C) &&
                   !propFrames.Any(f => f.Opcode == WorldOpcodes.ZoneCodexPromptTriggerS2C) &&
                   !propFrames.Any(f => f.Opcode == WorldOpcodes.ZonePropDespawnNotifyS2C),
                "Open-World PropInteract3 must not emit Tutorial CD_Tutorial_Map_001 or Forge prop despawn");
        });

        await RunTestAsync("38. Open World (20212) Player Death Cleanup, Dead/CC Cast Rejection, Weapon-Accurate Parry & Mid-Cast Swap", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var aoiGrid = new AoiGrid(worldOptions);
            var sessions = new WorldSessionRegistry();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var sim = new WorldSimulationEngine(NullLogger<WorldSimulationEngine>.Instance, worldOptions, cmdChannel, aoiGrid, sessions, embeddedRepo);
            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11028)
            {
                EntityId = 20000018UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                CurrentHp = 100,
                MaxHp = 5562,
                X = WorldPacketRouter.BlackhowlWolfCampCenter.X,
                Y = WorldPacketRouter.BlackhowlWolfCampCenter.Y,
                Z = WorldPacketRouter.BlackhowlWolfCampCenter.Z,
                HasPlaintextPosition = true
            };
            // Verify Zone 20212 MapLoadedAck clears default SNR_FI_CS_01_Nightmare ActiveCutsceneName so AI is never frozen
            var initOut = Channel.CreateUnbounded<RawPacketFrame>();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), initOut.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), initOut.Writer, CancellationToken.None);
            DrainUnpacked(initOut);
            Assert(string.IsNullOrEmpty(session.ActiveCutsceneName),
                $"Zone 20212 unlock must clear ActiveCutsceneName so Open-World AI is active, got '{session.ActiveCutsceneName}'");
            session.SpawnedNpcs.Clear();
            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 0, staffItem.ItemId);
            session.ActiveWeaponSlot = 0;

            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            DateTimeOffset now = DateTimeOffset.UtcNow;

            // 1. Q-Block perfect parry while holding Staff emits Staff's DefenseSkillId (not Greatsword's)
            uint expectedStaffDef = LibertyCore.World.Handlers.EquipmentAndWeaponHandler.ResolveActiveDefenseSkillId(session, embeddedRepo);
            Assert(expectedStaffDef != LibertyCore.World.Handlers.EquipmentAndWeaponHandler.GreatswordDefenseBaseId,
                "Staff DefenseSkillId must differ from GreatswordDefenseBaseId");
            session.BlockActiveUntilUtc = now.AddSeconds(2);
            var wolf1 = new NpcRuntimeState
            {
                EntityId = 991001UL,
                NpcTemplateId = 1000022,
                IsHostile = true,
                IsAggroed = true,
                AiState = NpcAiState.Attack,
                CurrentHp = 1200,
                MaxHp = 1200,
                X = session.X + 120.0f,
                Y = session.Y,
                Z = session.Z,
                HomeX = session.X + 120.0f,
                HomeY = session.Y,
                HomeZ = session.Z,
                PendingHitAtUtc = now.AddMilliseconds(-10),
                PendingDamage = 500,
                PendingSkillHash = 1882401476u,
                PendingEffectId = 1,
                NpcCastSequence = 10
            };
            session.SpawnedNpcs[wolf1.EntityId] = wolf1;
            InvokeStepTutorialNpcAi(sim, session, outbound.Writer, now);
            IReadOnlyList<RawPacketFrame> parryFrames = DrainUnpacked(outbound);
            RawPacketFrame? parryBarFrame = parryFrames.Cast<RawPacketFrame?>().FirstOrDefault(f => f!.Value.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C);
            Assert(parryBarFrame is not null,
                $"Expected ZoneActiveSkillBarNotifyS2C in parryFrames (count={parryFrames.Count}, ops={string.Join(",", parryFrames.Select(f => $"0x{f.Opcode:X8}"))})");
            ZoneActiveSkillBarNotify parryBar = ZoneActiveSkillBarNotify.Parser.ParseFrom(parryBarFrame!.Value.Payload.Span);
            Assert(parryBar.Entries.Any(e => e.SkillId == expectedStaffDef),
                $"Open-World Staff Q-parry must emit Staff defense SkillId {expectedStaffDef}");

            // 2. Lethal wolf hit reduces HP to 0, emits ZoneNpcDeathStateNotifyS2C for player, clears target & disengages mobs to Evade
            session.BlockActiveUntilUtc = DateTimeOffset.MinValue;
            session.CurrentTargetEntityId = wolf1.EntityId;
            session.CurrentHp = 20;
            wolf1.PendingHitAtUtc = now.AddMilliseconds(-10);
            wolf1.PendingDamage = 800;
            InvokeStepTutorialNpcAi(sim, session, outbound.Writer, now);
            IReadOnlyList<RawPacketFrame> deathFrames = DrainUnpacked(outbound);
            Assert(!session.IsAlive && session.CurrentHp == 0, $"Player must be dead (0 HP), got {session.CurrentHp}");
            Assert(session.CurrentTargetEntityId == 0 && wolf1.AiState == NpcAiState.Evade && !wolf1.IsAggroed,
                $"Player death must clear target and set hostile mobs to Evade, got Target={session.CurrentTargetEntityId} AiState={wolf1.AiState}");
            Assert(deathFrames.Any(f => f.Opcode == WorldOpcodes.ZoneNpcDeathStateNotifyS2C &&
                                        ZoneNpcDeathStateNotify.Parser.ParseFrom(f.Payload.Span).EntityId == session.EntityId),
                "Player death must emit ZoneNpcDeathStateNotifyS2C for player EntityId");

            // 3. Dead player cannot cast skills (cleanly rejected with ZoneSkillCastEndNotifyS2C and no pending hits)
            (_, List<uint> deadStaffButtons, _) = equipHandler.ResolveWeaponHotbarFromCatalog("Staff");
            uint deadStaffBase = deadStaffButtons[0];
            uint deadStaffVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, deadStaffBase);
            byte[] staffRejectCastPayload = CastPayload(deadStaffBase, deadStaffVariant);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, staffRejectCastPayload), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> deadCastFrames = DrainUnpacked(outbound);
            Assert(session.PendingPlayerHits.Count == 0 && deadCastFrames.Any(f => f.Opcode == WorldOpcodes.ZoneSkillCastEndNotifyS2C),
                "Dead player cast must be rejected cleanly with ZoneSkillCastEndNotifyS2C and 0 hits queued");

            // 4. Attack-disabled abnormal (abnormals.json) rejects offensive casts cleanly
            session.CurrentHp = session.MaxHp;
            AbnormalTemplateRecord atkDisable = embeddedRepo.Abnormals.Values.First(a => a.DisablesAttack);
            session.ApplyAbnormal(atkDisable, 10_000, now);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, staffRejectCastPayload), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> ccCastFrames = DrainUnpacked(outbound);
            Assert(session.PendingPlayerHits.Count == 0 && ccCastFrames.Any(f => f.Opcode == WorldOpcodes.ZoneSkillCastEndNotifyS2C),
                "Attack-disabled abnormal must reject offensive skill casts cleanly");

            // 5. Mid-cast weapon swap ('Y') from Staff emits ZoneSkillInstanceEndNotifyS2C for Staff PrimeSkillId
            session.ActiveAbnormals.Clear();
            uint staffPrimeId = LibertyCore.World.Handlers.EquipmentAndWeaponHandler.ResolveActivePrimeSkillId(session, embeddedRepo);
            session.PendingCastEndAtUtc = now.AddSeconds(1);
            equipHandler.HandleWeaponSwap(session, outbound.Writer, WorldOpcodes.ZoneWeaponSwapRequestC2S);
            IReadOnlyList<RawPacketFrame> swapFrames = DrainUnpacked(outbound);
            var endedHashes = swapFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneSkillInstanceEndNotifyS2C)
                .Select(f => ZoneSkillInstanceEndNotify.Parser.ParseFrom(f.Payload.Span).InstanceHash)
                .ToHashSet();
            Assert(endedHashes.Contains(staffPrimeId),
                $"Mid-cast weapon swap from Staff must end Staff PrimeSkillId {staffPrimeId}");
        });

        await RunTestAsync("39. Open World (20212) Friendly NPC Protection, Slot-0 Staff Ranged Auto-Target & 5-Hub Laslan Proximity Streaming", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11029)
            {
                EntityId = 20000019UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                X = WorldPacketRouter.KastletonTownHubCenter.X,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                HasPlaintextPosition = true
            };
            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 0, staffItem.ItemId);
            session.ActiveWeaponSlot = 0;

            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            // 1. Proximity streaming at Kastleton spawns both Kastleton Town (4) and nearby Kastleton Harbor (3) non-hostile NPCs
            List<RawPacketFrame> kastletonBatch = [];
            int kSpawned = WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(session, embeddedRepo, kastletonBatch);
            Assert(kSpawned >= 7 && session.SpawnedNpcs.Values.Any(n => n.IsWireEncodedNpcId),
                $"Kastleton + nearby Harbor proximity stream must spawn retail Kastleton NPCs + hub NPCs (>= 7), got {kSpawned}");
            NpcRuntimeState merchant = session.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2010063);
            Assert(!merchant.IsHostile && session.SpawnedNpcs.Values.Any(n => n.NpcTemplateId == 2020704),
                "Kastleton Merchant (2010063) and Harbor DockKeeper (2020704) must both be spawned non-hostile");

            // 2. Explicitly targeting friendly Kastleton Merchant and casting a Staff skill must reject cleanly (TargetNotHostile, 0 hits queued)
            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, embeddedRepo);
            (_, List<uint> staffButtons, _) = equipHandler.ResolveWeaponHotbarFromCatalog("Staff");
            uint staffCastBase = staffButtons[0];
            uint staffCastVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, staffCastBase);
            session.CurrentTargetEntityId = 0;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(staffCastBase, staffCastVariant, merchant.EntityId)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> friendlyCastFrames = DrainUnpacked(outbound);
            Assert(session.CurrentTargetEntityId == merchant.EntityId &&
                   session.PendingPlayerHits.Count == 0 &&
                   merchant.CurrentHp == merchant.MaxHp &&
                   friendlyCastFrames.Any(f => f.Opcode == WorldOpcodes.ZoneSkillCastEndNotifyS2C),
                $"Cast payload #9 friendly target must become CurrentTargetEntityId and reject cleanly with 0 damage, target={session.CurrentTargetEntityId}");

            // Unknown explicit cast target #9 must reject without auto-selecting another mob
            session.CurrentTargetEntityId = 0;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(staffCastBase, staffCastVariant, 999999999UL)), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(session.CurrentTargetEntityId == 0 && session.PendingPlayerHits.Count == 0,
                $"Unknown explicit cast target must reject without auto-select, target={session.CurrentTargetEntityId} hits={session.PendingPlayerHits.Count}");

            // 3. Slot-0 Staff auto-targets a hostile mob at 1200cm (>450cm melee cap) and queues combat hits
            session.CurrentTargetEntityId = 0;
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;
            var farBoar = new NpcRuntimeState
            {
                EntityId = 992001UL,
                NpcTemplateId = 1000019,
                IsHostile = true,
                CurrentHp = 2600,
                MaxHp = 2600,
                X = session.X + 1200.0f,
                Y = session.Y,
                Z = session.Z,
                HomeX = session.X + 1200.0f,
                HomeY = session.Y,
                HomeZ = session.Z
            };
            session.SpawnedNpcs[farBoar.EntityId] = farBoar;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(staffCastBase, staffCastVariant)), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(session.CurrentTargetEntityId == farBoar.EntityId && session.PendingPlayerHits.Count > 0,
                $"Slot-0 Staff must auto-target hostile mob at 1200cm and queue hit, target={session.CurrentTargetEntityId} hits={session.PendingPlayerHits.Count}");

            // 4. Walking to Golden Rye Pastures & Windhill Shores streams hostile Laslan hubs AND respects RespawningNpcs
            session.SpawnedNpcs.Clear();
            session.X = WorldPacketRouter.GoldenRyeFarmHubCenter.X;
            session.Y = WorldPacketRouter.GoldenRyeFarmHubCenter.Y;
            session.Z = WorldPacketRouter.GoldenRyeFarmHubCenter.Z;
            List<RawPacketFrame> ryeBatch = [];
            int ryeSpawned = WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(session, embeddedRepo, ryeBatch);
            Assert(ryeSpawned >= 3 && session.SpawnedNpcs.Values.Any(n => n.NpcTemplateId == 1000019 && n.IsHostile),
                $"Golden Rye Pastures stream must spawn >= 3 hostile mobs, got {ryeSpawned}");

            // Simulate killing 1000019 (moved to RespawningNpcs) -> proximity streamer must NOT prematurely respawn it
            NpcRuntimeState deadBoar = session.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 1000019);
            session.SpawnedNpcs.Remove(deadBoar.EntityId);
            deadBoar.RespawnAtUtc = DateTimeOffset.UtcNow.AddSeconds(35);
            session.RespawningNpcs.Add(deadBoar);
            List<RawPacketFrame> retryBatch = [];
            int reSpawned = WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(session, embeddedRepo, retryBatch);
            Assert(reSpawned == 0, $"Proximity streaming must honor 35s RespawningNpcs queue, but respawned {reSpawned}");

            session.X = WorldPacketRouter.WindhillShoresHubCenter.X;
            session.Y = WorldPacketRouter.WindhillShoresHubCenter.Y;
            session.Z = WorldPacketRouter.WindhillShoresHubCenter.Z;
            List<RawPacketFrame> shoreBatch = [];
            int shoreSpawned = WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(session, embeddedRepo, shoreBatch);
            Assert(shoreSpawned >= 3 && session.SpawnedNpcs.Values.Any(n => n.NpcTemplateId == 1000008 && n.IsHostile),
                $"Windhill Shores stream must spawn >= 3 hostile coastal mobs, got {shoreSpawned}");
        });

        await RunTestAsync("40. Open World (20212) Kastleton Encrypted SplineMove Does Not Drift Anchor Toward Distant Whispering Island", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11030)
            {
                EntityId = 20000020UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                X = WorldPacketRouter.KastletonTownHubCenter.X,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                AnchorX = WorldPacketRouter.KastletonTownHubCenter.X,
                AnchorY = WorldPacketRouter.KastletonTownHubCenter.Y,
                AnchorZ = WorldPacketRouter.KastletonTownHubCenter.Z,
                HasPlaintextPosition = true
            };
            // Distant Whispering Island hostile mob 4.1km away (as loaded from world_npcs.json)
            session.SpawnedNpcs[993001UL] = new NpcRuntimeState
            {
                EntityId = 993001UL,
                NpcTemplateId = 2020018,
                IsHostile = true,
                CurrentHp = 2600,
                MaxHp = 2600,
                X = -865212.0f,
                Y = 638857.0f,
                Z = -50000.0f,
                HomeX = -865212.0f,
                HomeY = 638857.0f,
                HomeZ = -50000.0f
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            // Send 5 encrypted SplineMove packets in Kastleton (matching live TL.exe log)
            byte[] encryptedSpline = new byte[118];
            Array.Fill<byte>(encryptedSpline, 0xAB);
            for (int i = 0; i < 5; i++)
            {
                await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneSplineMoveC2S, encryptedSpline), outbound.Writer, CancellationToken.None);
            }

            float drift = MathF.Sqrt(((session.AnchorX - WorldPacketRouter.KastletonTownHubCenter.X) * (session.AnchorX - WorldPacketRouter.KastletonTownHubCenter.X)) +
                                     ((session.AnchorY - WorldPacketRouter.KastletonTownHubCenter.Y) * (session.AnchorY - WorldPacketRouter.KastletonTownHubCenter.Y)));
            Assert(drift < 1.0f, $"Encrypted movement in Kastleton must NOT drift anchor toward 4.1km Whispering Island mob, drifted {drift:F1}cm");

            // Local hostile mob 20m away (inside 100m cap) SHOULD advance anchor smoothly
            session.SpawnedNpcs[993002UL] = new NpcRuntimeState
            {
                EntityId = 993002UL,
                NpcTemplateId = 1000022,
                IsHostile = true,
                CurrentHp = 2600,
                MaxHp = 2600,
                X = WorldPacketRouter.KastletonTownHubCenter.X + 2000.0f,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                HomeX = WorldPacketRouter.KastletonTownHubCenter.X + 2000.0f,
                HomeY = WorldPacketRouter.KastletonTownHubCenter.Y,
                HomeZ = WorldPacketRouter.KastletonTownHubCenter.Z
            };
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneSplineMoveC2S, encryptedSpline), outbound.Writer, CancellationToken.None);
            Assert(session.AnchorX > WorldPacketRouter.KastletonTownHubCenter.X + 200.0f,
                $"Encrypted movement near local hostile mob (<100m) must advance anchor, AnchorX={session.AnchorX:F1}");
        });

        await RunTestAsync("41. Open World (20212) TargetSelect Range/Town Fallback, Staff Sheathe Cleanup & Escape Arrival Hub Spawn", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11031)
            {
                EntityId = 20000021UL,
                CharacterId = (ulong)charRepo.Character.CharacterId,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                X = WorldPacketRouter.KastletonTownHubCenter.X,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                AnchorX = WorldPacketRouter.KastletonTownHubCenter.X,
                AnchorY = WorldPacketRouter.KastletonTownHubCenter.Y,
                AnchorZ = WorldPacketRouter.KastletonTownHubCenter.Z,
                HasPlaintextPosition = false,
                EncryptedMoveCreditCm = 3000.0f
            };
            // Distant Whispering Island hostile 4.1km away + nearby Kastleton merchant 4m away
            session.SpawnedNpcs[994001UL] = new NpcRuntimeState
            {
                EntityId = 994001UL,
                NpcTemplateId = 2020018,
                IsHostile = true,
                CurrentHp = 2600,
                MaxHp = 2600,
                X = -865212.0f,
                Y = 638857.0f,
                Z = -50000.0f,
                HomeX = -865212.0f,
                HomeY = 638857.0f,
                HomeZ = -50000.0f
            };
            session.SpawnedNpcs[994002UL] = new NpcRuntimeState
            {
                EntityId = 994002UL,
                NpcTemplateId = 2010063,
                IsHostile = false,
                CurrentHp = 2600,
                MaxHp = 2600,
                X = WorldPacketRouter.KastletonTownHubCenter.X + 350.0f,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y + 150.0f,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                HomeX = WorldPacketRouter.KastletonTownHubCenter.X + 350.0f,
                HomeY = WorldPacketRouter.KastletonTownHubCenter.Y + 150.0f,
                HomeZ = WorldPacketRouter.KastletonTownHubCenter.Z
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            // 1. TargetSelect 0x12346F23 selects the exact entity id sent by the client (nearby Merchant 994002); never auto-guesses
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneTargetSelectC2S, TargetSelectPayload(994002UL)), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(session.CurrentTargetEntityId == 994002UL,
                $"Kastleton TargetSelect must select nearby town Merchant (994002), not 4.1km hostile, got {session.CurrentTargetEntityId}");
            Assert(session.PrimaryCombatNpcEntityId == 0UL,
                $"Selecting friendly town NPC must not set PrimaryCombatNpcEntityId, got {session.PrimaryCombatNpcEntityId}");
            Assert(MathF.Abs(session.AnchorX - WorldPacketRouter.KastletonTownHubCenter.X) < 1.0f,
                $"Selecting friendly NPC must not drift Anchor, got {session.AnchorX:F1}");

            // 2. Adding two local Blackhowl wolves (<50m) makes TargetSelect lock the requested hostile (994003 / 994004)
            session.SpawnedNpcs[994003UL] = new NpcRuntimeState
            {
                EntityId = 994003UL,
                NpcTemplateId = 1000022,
                IsHostile = true,
                CurrentHp = 2600,
                MaxHp = 2600,
                X = WorldPacketRouter.KastletonTownHubCenter.X + 800.0f,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                HomeX = WorldPacketRouter.KastletonTownHubCenter.X + 800.0f,
                HomeY = WorldPacketRouter.KastletonTownHubCenter.Y,
                HomeZ = WorldPacketRouter.KastletonTownHubCenter.Z
            };
            session.SpawnedNpcs[994004UL] = new NpcRuntimeState
            {
                EntityId = 994004UL,
                NpcTemplateId = 1000023,
                IsHostile = true,
                CurrentHp = 2600,
                MaxHp = 2600,
                X = WorldPacketRouter.KastletonTownHubCenter.X + 1100.0f,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                HomeX = WorldPacketRouter.KastletonTownHubCenter.X + 1100.0f,
                HomeY = WorldPacketRouter.KastletonTownHubCenter.Y,
                HomeZ = WorldPacketRouter.KastletonTownHubCenter.Z
            };
            session.HasPlaintextPosition = true;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneTargetSelectC2S, TargetSelectPayload(994003UL)), outbound.Writer, CancellationToken.None);
            ulong firstHostile = session.CurrentTargetEntityId;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneTargetSelectC2S, TargetSelectPayload(994004UL)), outbound.Writer, CancellationToken.None);
            ulong secondHostile = session.CurrentTargetEntityId;
            DrainUnpacked(outbound);
            Assert(firstHostile == 994003UL && secondHostile == 994004UL,
                $"TargetSelect must lock requested wolves (994003 -> 994004), got {firstHostile} -> {secondHostile}");

            // 3. HandleCombatStateToggle while holding Staff ends Staff PrimeSkillId
            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 0, staffItem.ItemId);
            session.ActiveWeaponSlot = 0;
            uint staffPrimeId = LibertyCore.World.Handlers.EquipmentAndWeaponHandler.ResolveActivePrimeSkillId(session, embeddedRepo);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneCombatStateToggleC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> sheatheFrames = DrainUnpacked(outbound);
            var endedHashes = sheatheFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneSkillInstanceEndNotifyS2C)
                .Select(f => ZoneSkillInstanceEndNotify.Parser.ParseFrom(f.Payload.Span).InstanceHash)
                .ToHashSet();
            Assert(endedHashes.Contains(staffPrimeId),
                $"CombatStateToggle while holding Staff must end Staff PrimeSkillId {staffPrimeId}");

            // 4. HandleEscapeWarpAckAsync arriving at Kastleton auto-populates Kastleton hub NPCs
            session.SpawnedNpcs.Clear();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEscapeWarpAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> escapeFrames = DrainUnpacked(outbound);
            Assert(session.SpawnedNpcs.Values.Any(n => n.NpcTemplateId == 2010063) &&
                   escapeFrames.Any(f => f.Opcode == WorldOpcodes.ZoneNpcSpawnNotifyS2C),
                "EscapeWarpAck arriving at Kastleton must auto-populate Kastleton hub NPCs");
        });

        await RunTestAsync("42. Open World (20212) Revive Cleanup & Hub Spawn, All-Weapon Reject Clear & Single-Hit Staff Spell Cadence", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11032)
            {
                EntityId = 20000022UL,
                CharacterId = (ulong)charRepo.Character.CharacterId,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                CurrentHp = 0,
                MaxHp = 5562,
                IsMorphed = true,
                MoveSpeed = 1000.0f,
                CurrentTargetEntityId = 99999UL,
                X = WorldPacketRouter.KastletonTownHubCenter.X + 400.0f,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y - 300.0f,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                HasPlaintextPosition = true
            };
            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 0, staffItem.ItemId);
            session.ActiveWeaponSlot = 0;
            uint staffPrimeId = LibertyCore.World.Handlers.EquipmentAndWeaponHandler.ResolveActivePrimeSkillId(session, embeddedRepo);
            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, embeddedRepo);
            (_, List<uint> staffButtons, _) = equipHandler.ResolveWeaponHotbarFromCatalog("Staff");
            uint staffCastBase = staffButtons[0];
            uint staffCastVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, staffCastBase);
            byte[] staffCastPayload = CastPayload(staffCastBase, staffCastVariant);

            // 1. Rejected cast while dead with Staff emits ZoneSkillInstanceEndNotifyS2C for Staff PrimeSkillId
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, staffCastPayload), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> rejectFrames = DrainUnpacked(outbound);
            var rejectEnded = rejectFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneSkillInstanceEndNotifyS2C)
                .Select(f => ZoneSkillInstanceEndNotify.Parser.ParseFrom(f.Payload.Span).InstanceHash)
                .ToHashSet();
            Assert(rejectEnded.Contains(staffPrimeId),
                $"Rejected Staff cast in Zone 20212 must end Staff PrimeSkillId {staffPrimeId}");

            // 2. RespawnAtSafePlaceAsync clears debuffs/morph/target, unlocks input, and populates LA_CastlerTown hub NPCs
            AbnormalTemplateRecord debuff = embeddedRepo.Abnormals.Values.First(a => a.DisablesAttack);
            session.ApplyAbnormal(debuff, 10_000, DateTimeOffset.UtcNow);
            await router.RespawnAtSafePlaceAsync(session, outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> reviveFrames = DrainUnpacked(outbound);
            Assert(session.IsAlive && session.ActiveAbnormals.Count == 0 && !session.IsMorphed && session.CurrentTargetEntityId == 0,
                $"Revive must restore life and clear debuffs/morph/target, got Alive={session.IsAlive} Abn={session.ActiveAbnormals.Count} Morph={session.IsMorphed}");
            Assert(reviveFrames.Any(f => f.Opcode == WorldOpcodes.ZoneInputControlNotifyS2C) &&
                   session.SpawnedNpcs.Values.Any(n => n.NpcTemplateId == 2010063),
                "Revive at Kastleton must emit ZoneInputControlNotifyS2C and auto-populate Kastleton hub NPCs");

            // 3. Slot-0 Staff hotbar spell (55B) queues 1 hit (not Valiant Brawl's 3-hit melee cadence) at 1200cm range
            var wolf = new NpcRuntimeState
            {
                EntityId = 995001UL,
                NpcTemplateId = 1000022,
                IsHostile = true,
                CurrentHp = 2600,
                MaxHp = 2600,
                X = session.X + 1200.0f,
                Y = session.Y,
                Z = session.Z,
                HomeX = session.X + 1200.0f,
                HomeY = session.Y,
                HomeZ = session.Z
            };
            session.SpawnedNpcs[wolf.EntityId] = wolf;
            session.CurrentTargetEntityId = wolf.EntityId;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(staffCastBase, staffCastVariant, wolf.EntityId)), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(session.PendingPlayerHits.Count == 1,
                $"Slot-0 Staff hotbar spell must queue 1 hit (not 3-hit melee Valiant Brawl), got {session.PendingPlayerHits.Count}");
        });

        await RunTestAsync("43. Open World (20212) Dynamic 10-Weapon Charged Casts, Escape Aggro/Morph Reset & Unified Quest Level-Up Vitals", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var aoiGrid = new AoiGrid(worldOptions);
            var sessions = new WorldSessionRegistry();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var sim = new WorldSimulationEngine(NullLogger<WorldSimulationEngine>.Instance, worldOptions, cmdChannel, aoiGrid, sessions, embeddedRepo);
            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11033)
            {
                EntityId = 20000023UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                IsMorphed = true,
                MoveSpeed = 1000.0f,
                Level = 1,
                Experience = 900,
                CurrentHp = 1200,
                MaxHp = 5562,
                CurrentMp = 200,
                MaxMp = 3000,
                X = WorldPacketRouter.BlackhowlWolfCampCenter.X,
                Y = WorldPacketRouter.BlackhowlWolfCampCenter.Y,
                Z = WorldPacketRouter.BlackhowlWolfCampCenter.Z,
                HasPlaintextPosition = true
            };
            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 0, staffItem.ItemId);
            session.ActiveWeaponSlot = 0;

            var wolf = new NpcRuntimeState
            {
                EntityId = 996001UL,
                NpcTemplateId = 1000022,
                IsHostile = true,
                IsAggroed = true,
                AiState = NpcAiState.Chase,
                CurrentHp = 2600,
                MaxHp = 2600,
                X = session.X + 800.0f,
                Y = session.Y,
                Z = session.Z,
                HomeX = session.X + 800.0f,
                HomeY = session.Y,
                HomeZ = session.Z
            };
            session.SpawnedNpcs[wolf.EntityId] = wolf;
            session.CurrentTargetEntityId = wolf.EntityId;

            // 1. Dynamic charged cast (0x12344443 -> 0x12344444 -> release 0x12344457) with Staff echoes base hash & matching Sequence
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            (_, List<uint> staffButtons, _) = equipHandler.ResolveWeaponHotbarFromCatalog("Staff");
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneGrappleCastC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneSkillTriggerC2S, TriggerPayload(1895887488u)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> chargeFrames = DrainUnpacked(outbound);
            ZoneSkillChargeAck chargeAck = ZoneSkillChargeAck.Parser.ParseFrom(chargeFrames.First(f => f.Opcode == WorldOpcodes.ZoneGrappleCastAckS2C).Payload.Span);
            ZoneEntityCombatStateNotify chargeExec = ZoneEntityCombatStateNotify.Parser.ParseFrom(chargeFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C).Payload.Span);
            uint staffChargeVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, staffButtons[0]);
            Assert(chargeAck.SkillHash == staffButtons[0] &&
                   chargeExec.StateHash == staffChargeVariant &&
                   chargeAck.CastSequence == chargeExec.Sequence,
                $"Open-World Staff charged release must echo base {staffButtons[0]} and cast variant {staffChargeVariant} with sequence {chargeAck.CastSequence}");

            // 2. StepPendingEscapeWarp resets IsMorphed and wolf IsAggroed=false
            session.PendingEscapeWarpAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(-50);
            session.PendingEscapeDestX = WorldPacketRouter.KastletonTownHubCenter.X;
            session.PendingEscapeDestY = WorldPacketRouter.KastletonTownHubCenter.Y;
            session.PendingEscapeDestZ = WorldPacketRouter.KastletonTownHubCenter.Z;
            sim.StepPendingEscapeWarp(session, outbound.Writer, DateTimeOffset.UtcNow);
            DrainUnpacked(outbound);
            Assert(!session.IsMorphed && !wolf.IsAggroed && wolf.AiState == NpcAiState.Idle,
                $"StepPendingEscapeWarp must clear IsMorphed & wolf IsAggroed, got Morph={session.IsMorphed} WolfAggro={wolf.IsAggroed}");

            // 3. Completing a quest crossing levels.json 1028 threshold scales MaxHp/MaxMp, refills vitals, and emits 0x12346E77
            QuestTemplateEntity anyQuest = catalog.Quests.Values.First();
            LibertyCore.World.OpenWorld.OpenWorldRpgService.AcceptQuest(session, embeddedRepo, anyQuest.QuestId, goal: 1, outbound.Writer);
            LibertyCore.World.OpenWorld.OpenWorldRpgService.AdvanceQuest(session, embeddedRepo, anyQuest.QuestId, delta: 1, outbound.Writer);
            IReadOnlyList<RawPacketFrame> questFrames = DrainUnpacked(outbound);
            Assert(session.Level == 2 && session.MaxHp == 5762 && session.MaxMp == 3100 && session.CurrentHp == session.MaxHp && session.CurrentMp == session.MaxMp,
                $"Quest level-up must scale & refill vitals to 5762/3100, got Lv.{session.Level} {session.CurrentHp}/{session.MaxHp} MP={session.CurrentMp}/{session.MaxMp}");
            Assert(questFrames.Any(f => f.Opcode == WorldOpcodes.ZonePlayerStatsUpdateS2C),
                "Quest level-up must emit ZonePlayerStatsUpdateS2C (0x12346E77)");
        });

        await RunTestAsync("44. Open World (20212) Organic Wildlife Patrols & Evade/Leash HP Reset", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var aoiGrid = new AoiGrid(worldOptions);
            var sessions = new WorldSessionRegistry();
            var sim = new WorldSimulationEngine(NullLogger<WorldSimulationEngine>.Instance, worldOptions, cmdChannel, aoiGrid, sessions, embeddedRepo);

            // 1. Friendly Kastleton town NPCs remain stationary (0 waypoints), while hostile Blackhowl wolves get 2-point patrols
            var townSession = new WorldSessionState(Guid.NewGuid(), 11034)
            {
                EntityId = 20000024UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                X = WorldPacketRouter.KastletonTownHubCenter.X,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                HasPlaintextPosition = true
            };
            List<RawPacketFrame> townBatch = [];
            WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(townSession, embeddedRepo, townBatch);
            NpcRuntimeState merchant = townSession.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2010063);
            Assert(merchant.PatrolWaypoints.Count == 0, $"Friendly merchant must stay stationary (0 waypoints), got {merchant.PatrolWaypoints.Count}");

            // Stand 4km away so wolves stay Idle and patrol peacefully via ZoneNpcMoveToNotifyS2C (0x12347A53)
            var wolfSession = new WorldSessionState(Guid.NewGuid(), 11035)
            {
                EntityId = 20000025UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                X = WorldPacketRouter.BlackhowlWolfCampCenter.X,
                Y = WorldPacketRouter.BlackhowlWolfCampCenter.Y,
                Z = WorldPacketRouter.BlackhowlWolfCampCenter.Z,
                HasPlaintextPosition = true
            };
            List<RawPacketFrame> wolfBatch = [];
            WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(wolfSession, embeddedRepo, wolfBatch);
            NpcRuntimeState wolf = wolfSession.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 1000022);
            Assert(wolf.PatrolWaypoints.Count == 2 && wolf.WalkSpeed == 180.0f,
                $"Hostile Blackhowl wolf must have 2-point patrol at 180 cm/s, got WPs={wolf.PatrolWaypoints.Count} Walk={wolf.WalkSpeed}");

            // Move player >40m away so wolf is out of aggro range, tick AI -> must emit ZoneNpcMoveToNotifyS2C
            wolfSession.X = WorldPacketRouter.BlackhowlWolfCampCenter.X + 4000.0f;
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InvokeStepTutorialNpcAi(sim, wolfSession, outbound.Writer, now);
            IReadOnlyList<RawPacketFrame> patrolFrames = DrainUnpacked(outbound);
            Assert(patrolFrames.Any(f => f.Opcode == WorldOpcodes.ZoneMoveSyncS2C),
                "Un-aggroed Blackhowl wildlife must patrol via ZoneMoveSyncS2C (0x12347A78)");

            // 2. Damaged wolf in NpcAiState.Evade returning within 90cm of Home resets CurrentHp == MaxHp and AiState == Idle
            wolf.CurrentHp = 500;
            wolf.IsAggroed = false;
            wolf.AiState = NpcAiState.Evade;
            wolf.X = wolf.HomeX + 50.0f;
            wolf.Y = wolf.HomeY;
            wolf.Z = wolf.HomeZ;
            wolf.NextMoveUtc = DateTimeOffset.MinValue;
            InvokeStepTutorialNpcAi(sim, wolfSession, outbound.Writer, now.AddSeconds(1));
            DrainUnpacked(outbound);
            Assert(wolf.AiState == NpcAiState.Idle && wolf.CurrentHp == wolf.MaxHp,
                $"Evading Open-World wolf returning home must reset HP ({wolf.CurrentHp}/{wolf.MaxHp}) & Idle ({wolf.AiState})");
        });

        await RunTestAsync("45. Out-of-Leash Damaged NPC No-Spam & Laslan Coordinate Auto-Promotion (20202 -> 20212)", async () =>
        {
            // 1. Out-of-leash damaged NPC must NOT enter an Aggro -> Evade spam loop when targeted from afar
            (WorldPacketRouter _, WorldSimulationEngine sim, WorldSessionState session, Channel<RawPacketFrame> outbound, _) =
                await CreateEnteredTutorialSessionAsync();

            NpcRuntimeState mob = session.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2020018);
            mob.CurrentHp = mob.MaxHp / 2;
            mob.IsAggroed = false;
            mob.AiState = NpcAiState.Idle;
            session.CurrentTargetEntityId = mob.EntityId;
            session.X = mob.HomeX + 4000.0f;
            session.Y = mob.HomeY;
            session.Z = mob.HomeZ;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            InvokeStepTutorialNpcAi(sim, session, outbound.Writer, now);
            IReadOnlyList<RawPacketFrame> farFrames = DrainUnpacked(outbound);
            Assert(!mob.IsAggroed && !farFrames.Any(f => f.Opcode == WorldOpcodes.ZoneTargetSelectNotifyS2C),
                $"Damaged NPC >40m away must NOT aggro (IsAggroed={mob.IsAggroed}, TargetSelectCount={farFrames.Count(f => f.Opcode == WorldOpcodes.ZoneTargetSelectNotifyS2C)})");

            // Move player within 18m (< LeashRangeCm - 300) of mob's current position at same Z -> ranged pull on damaged target MUST aggro
            session.X = mob.X + 1800.0f;
            session.Y = mob.Y;
            session.Z = mob.Z;
            InvokeStepTutorialNpcAi(sim, session, outbound.Writer, now.AddSeconds(1));
            IReadOnlyList<RawPacketFrame> nearFrames = DrainUnpacked(outbound);
            Assert(mob.IsAggroed && nearFrames.Any(f => f.Opcode == WorldOpcodes.ZoneTargetSelectNotifyS2C),
                "Damaged locked NPC within 18m & corridor Z must aggro normally");

            // 2. Coordinate classifier distinguishes Whispering Island (20202) from Kastleton/Laslan (20212)
            Assert(!WorldPacketRouter.IsOpenWorldLaslanCoordinates(-881360.25f, 617221.81f),
                "Whispering Island default spawn must not classify as Laslan Open World");
            Assert(!WorldPacketRouter.IsOpenWorldLaslanCoordinates(-856148.8f, 630716.6f),
                "Tutorial beach coordinates must not classify as Laslan Open World");
            Assert(WorldPacketRouter.IsOpenWorldLaslanCoordinates(WorldPacketRouter.KastletonTownHubCenter.X, WorldPacketRouter.KastletonTownHubCenter.Y),
                "Kastleton Town Center must classify as Laslan Open World");
            Assert(WorldPacketRouter.IsOpenWorldLaslanCoordinates(-460778.1f, 512259.3f),
                "Blackhowl Plains coordinates must classify as Laslan Open World");

            // 3. Character saved with ZoneId=20202 at Blackhowl Plains auto-promotes to Zone 20212 on ZoneEnter
            var charRepo = new InMemoryCharacterRepository();
            charRepo.Character.ZoneId = (int)WorldPacketRouter.TutorialZoneId;
            charRepo.Character.PosX = -460778.1f;
            charRepo.Character.PosY = 512259.3f;
            charRepo.Character.PosZ = -48148.8f;
            var gameData = new InMemoryGameDataRepository();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, new WorldCommandChannel(), gameData);
            var promoSession = new WorldSessionState(Guid.NewGuid(), 11000);
            var promoOutbound = Channel.CreateUnbounded<RawPacketFrame>();
            byte[] enterReq = new ZoneEnterRequest
            {
                SessionLabel = "Vaelor",
                Ticket = new GateWorldTransferTicket { TransferTicket = "test-ticket" }
            }.ToByteArray();
            await router.HandleFrameAsync(promoSession, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), promoOutbound.Writer, CancellationToken.None);

            Assert(promoSession.ZoneId == WorldPacketRouter.OpenWorldZoneId,
                $"Laslan coordinates saved under Zone 20202 must auto-promote to Zone 20212, got {promoSession.ZoneId}");
            Assert(promoSession.CutsceneCompleted && string.IsNullOrEmpty(promoSession.ActiveCutsceneName),
                "Auto-promoted Open-World session must have CutsceneCompleted=true and empty ActiveCutsceneName");
            Assert(charRepo.Character.ZoneId == (int)WorldPacketRouter.OpenWorldZoneId && charRepo.SavedPositions.Any(p => p.ZoneId == (int)WorldPacketRouter.OpenWorldZoneId),
                "Auto-promotion must persist ZoneId=20212 back to character repository");
        });

        await RunTestAsync("46. Open World (20212) Clean PropInteract 1/2, Cutscene/Prompt Leak Guards & Morph Dead/CC/Combat Auto-Cancel", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            charRepo.Character.ZoneId = (int)WorldPacketRouter.OpenWorldZoneId;
            charRepo.Character.PosX = WorldPacketRouter.KastletonTownHubCenter.X;
            charRepo.Character.PosY = WorldPacketRouter.KastletonTownHubCenter.Y;
            charRepo.Character.PosZ = WorldPacketRouter.KastletonTownHubCenter.Z;
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var session = new WorldSessionState(Guid.NewGuid(), 11000);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            byte[] enterReq = new ZoneEnterRequest
            {
                SessionLabel = "Vaelor",
                Ticket = new GateWorldTransferTicket { TransferTicket = "test-ticket" }
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);

            // 1. PropInteract 1/2 in Zone 20212 must echo targeted prop/NPC ID instead of Tutorial Forge (26279418UL)
            const ulong targetId = 26910001UL;
            session.CurrentTargetEntityId = targetId;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract1C2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract2C2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> propFrames = DrainUnpacked(outbound);
            ZonePropInteractReply p1 = ZonePropInteractReply.Parser.ParseFrom(propFrames.First(f => f.Opcode == WorldOpcodes.ZonePropInteract1S2C).Payload.Span);
            ZonePropInteractReply p2 = ZonePropInteractReply.Parser.ParseFrom(propFrames.First(f => f.Opcode == WorldOpcodes.ZonePropInteract2S2C).Payload.Span);
            Assert(p1.PropEntityId == targetId && p2.PropEntityId == targetId && p2.StatusCode == 0,
                $"Open-World PropInteract 1/2 must echo target {targetId} cleanly, got p1={p1.PropEntityId} p2={p2.PropEntityId} status={p2.StatusCode}");

            // 2. CutsceneFinish & TutorialPromptClose in Zone 20212 must never emit Tutorial steps, codex dialogs, or force Dash morph
            session.CutsceneCompleted = false;
            session.ActiveCutsceneName = "Test";
            session.IsMorphed = false;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneCutsceneFinishC2S, new byte[24]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> finishFrames = DrainUnpacked(outbound);
            Assert(session.CutsceneCompleted && string.IsNullOrEmpty(session.ActiveCutsceneName),
                "Open-World CutsceneFinish must set CutsceneCompleted=true and clear ActiveCutsceneName");
            Assert(!finishFrames.Any(f => f.Opcode == WorldOpcodes.ZoneTutorialStepNotifyS2C || f.Opcode == WorldOpcodes.ZoneLevelSequenceStartNotifyS2C),
                "Open-World CutsceneFinish must never emit TutorialStep or NightmareWallLight sequence");

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneTutorialPromptCloseC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneTutorialPromptCloseC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> promptFrames = DrainUnpacked(outbound);
            Assert(!promptFrames.Any(f => f.Opcode == WorldOpcodes.ZoneCodexDialogNotifyS2C || f.Opcode == WorldOpcodes.ZoneMorphTransformNotifyS2C) && !session.IsMorphed,
                "Open-World TutorialPromptClose must never emit CD_Tutorial_* codex dialogs or force-morph");

            // 3. Morph activation blocked while dead or move-disabled, and auto-cancelled when casting a combat skill
            session.CurrentHp = 0;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMorphActivateC2S, new byte[21]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> deadMorphFrames = DrainUnpacked(outbound);
            Assert(!session.IsMorphed && !deadMorphFrames.Any(f => f.Opcode == WorldOpcodes.ZoneMorphTransformNotifyS2C),
                "Dead player must not morph in Open World");

            session.CurrentHp = session.MaxHp;
            AbnormalTemplateRecord moveDisable = embeddedRepo.Abnormals.Values.FirstOrDefault(a => a.DisablesMove)
                ?? new AbnormalTemplateRecord(999901, "TestMoveDisable", "Stun", true, 1, 10000, true, false, false);
            session.ApplyAbnormal(moveDisable, 10_000, DateTimeOffset.UtcNow);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMorphActivateC2S, new byte[21]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> ccMorphFrames = DrainUnpacked(outbound);
            Assert(!session.IsMorphed && !ccMorphFrames.Any(f => f.Opcode == WorldOpcodes.ZoneMorphTransformNotifyS2C),
                "Move-disabled player must not morph in Open World");

            session.ActiveAbnormals.Clear();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMorphActivateC2S, new byte[21]), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(session.IsMorphed && session.MoveSpeed > 600.0f,
                $"Healthy Open-World player must morph cleanly (IsMorphed={session.IsMorphed}, Speed={session.MoveSpeed})");

            // Spawn a hostile wolf nearby, cast LMB while morphed -> must auto-unmorph to Human (MorphId=2) before combat cast
            NpcRuntimeState? wolf = await router.SpawnCatalogNpcAsync(session, 1000022, session.X + 180.0f, session.Y, session.Z, hostileOverride: true, outbound.Writer, CancellationToken.None);
            Assert(wolf is not null, "SpawnCatalogNpcAsync must spawn hostile wolf 1000022");
            session.CurrentTargetEntityId = wolf!.EntityId;
            DrainUnpacked(outbound);

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, BasicCastPayload()), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> castFrames = DrainUnpacked(outbound);
            Assert(!session.IsMorphed && MathF.Abs(session.MoveSpeed - 600.0f) < 0.01f,
                $"Casting combat skill while morphed in Open World must unmorph (IsMorphed={session.IsMorphed}, Speed={session.MoveSpeed})");
            int unmorphIdx = -1;
            int combatIdx = -1;
            for (int i = 0; i < castFrames.Count; i++)
            {
                if (unmorphIdx < 0 && castFrames[i].Opcode == WorldOpcodes.ZoneMorphTransformNotifyS2C)
                {
                    ZoneMorphTransformNotify m = ZoneMorphTransformNotify.Parser.ParseFrom(castFrames[i].Payload.Span);
                    if (m.MorphId == 2u) unmorphIdx = i;
                }
                if (combatIdx < 0 && castFrames[i].Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C)
                {
                    combatIdx = i;
                }
            }
            Assert(unmorphIdx >= 0 && combatIdx > unmorphIdx,
                $"Combat cast while morphed must emit MorphId=2 unmorph before ZoneEntityCombatStateNotifyS2C (unmorphIdx={unmorphIdx}, combatIdx={combatIdx})");
        });

        await RunTestAsync("47. Complete Morph Controller Cleanup on Stamina Depletion & Escape Warp (1926950088/1900079508 + Human MorphId=2)", async () =>
        {
            var charRepo = new InMemoryCharacterRepository();
            charRepo.Character.ZoneId = (int)WorldPacketRouter.OpenWorldZoneId;
            charRepo.Character.PosX = WorldPacketRouter.KastletonTownHubCenter.X;
            charRepo.Character.PosY = WorldPacketRouter.KastletonTownHubCenter.Y;
            charRepo.Character.PosZ = WorldPacketRouter.KastletonTownHubCenter.Z;
            var gameData = new InMemoryGameDataRepository();
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, gameData);
            var sim = new WorldSimulationEngine(NullLogger<WorldSimulationEngine>.Instance, worldOptions, cmdChannel, new AoiGrid(worldOptions), new WorldSessionRegistry(), gameData);
            var session = new WorldSessionState(Guid.NewGuid(), 11000);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            byte[] enterReq = new ZoneEnterRequest
            {
                SessionLabel = "Vaelor",
                Ticket = new GateWorldTransferTicket { TransferTicket = "test-ticket" }
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);

            // 1. Stamina depletion must emit full controller removal (1926950088 + 1900079508) + Human MorphId=2
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMorphActivateC2S, new byte[21]), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(session.IsMorphed && session.MorphStateSeqA > 0 && session.MorphStateSeqB > 0,
                "MorphActivate must set IsMorphed=true and positive MorphStateSeqA/B");

            session.CurrentStamina = 5;
            MethodInfo regenMethod = typeof(WorldSimulationEngine).GetMethod("StepSessionVitalsRegen", BindingFlags.Static | BindingFlags.NonPublic)!;
            regenMethod.Invoke(null, [session, outbound.Writer, DateTimeOffset.UtcNow]);
            IReadOnlyList<RawPacketFrame> stamFrames = DrainUnpacked(outbound);
            Assert(!session.IsMorphed && MathF.Abs(session.MoveSpeed - 600.0f) < 0.01f && session.MorphStateSeqA == 0 && session.MorphStateSeqB == 0,
                "Stamina depletion must reset IsMorphed, MoveSpeed=600, and MorphStateSeqA/B");
            HashSet<uint> stamRemoved = stamFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneActorStateRemoveNotifyS2C)
                .Select(f => ZoneActorStateRemoveNotify.Parser.ParseFrom(f.Payload.Span).StateHash)
                .ToHashSet();
            Assert(stamRemoved.Contains(1926950088u) && stamRemoved.Contains(1900079508u) &&
                   stamFrames.Any(f => f.Opcode == WorldOpcodes.ZoneMorphTransformNotifyS2C && ZoneMorphTransformNotify.Parser.ParseFrom(f.Payload.Span).MorphId == 2u),
                "Stamina depletion must emit ZoneActorStateRemoveNotifyS2C for 1926950088 & 1900079508 plus Human MorphId=2");

            // 2. Escape warp completion must emit full controller removal (1926950088 + 1900079508) + Human MorphId=2
            session.CurrentStamina = session.MaxStamina;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMorphActivateC2S, new byte[21]), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            session.PendingEscapeDestX = WorldPacketRouter.KastletonTownHubCenter.X;
            session.PendingEscapeDestY = WorldPacketRouter.KastletonTownHubCenter.Y;
            session.PendingEscapeDestZ = WorldPacketRouter.KastletonTownHubCenter.Z;
            session.PendingEscapeWarpAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
            sim.StepPendingEscapeWarp(session, outbound.Writer, DateTimeOffset.UtcNow);
            IReadOnlyList<RawPacketFrame> escFrames = DrainUnpacked(outbound);
            Assert(!session.IsMorphed && MathF.Abs(session.MoveSpeed - 600.0f) < 0.01f,
                "Escape warp completion must clear IsMorphed and restore MoveSpeed=600");
            HashSet<uint> escRemoved = escFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneActorStateRemoveNotifyS2C)
                .Select(f => ZoneActorStateRemoveNotify.Parser.ParseFrom(f.Payload.Span).StateHash)
                .ToHashSet();
            Assert(escRemoved.Contains(1926950088u) && escRemoved.Contains(1900079508u) &&
                   escFrames.Any(f => f.Opcode == WorldOpcodes.ZoneMorphTransformNotifyS2C && ZoneMorphTransformNotify.Parser.ParseFrom(f.Payload.Span).MorphId == 2u),
                "Escape warp completion must emit ZoneActorStateRemoveNotifyS2C for 1926950088 & 1900079508 plus Human MorphId=2");
        });

        await RunTestAsync("48. Open World (20212) Non-Starter LMB Variant Integrity, Distinct Hotbar 1-4 Cooldowns & Swapped-Slot Greatsword", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            ItemTemplateEntity gsItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Greatsword", StringComparison.OrdinalIgnoreCase));

            var charRepo = new InMemoryCharacterRepository();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, new WorldCommandChannel(), embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000048UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                X = WorldPacketRouter.KastletonTownHubCenter.X,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                HasPlaintextPosition = true,
                ActiveWeaponSlot = 0
            };

            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 0, staffItem.ItemId);
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, embeddedRepo, 1, gsItem.ItemId);
            NpcRuntimeState? wolf = await router.SpawnCatalogNpcAsync(session, 1000022, session.X + 200.0f, session.Y, session.Z, hostileOverride: true, outbound.Writer, CancellationToken.None);
            session.CurrentTargetEntityId = wolf!.EntityId;
            DrainUnpacked(outbound);

            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, embeddedRepo);

            // 1. Staff LMB must keep Staff PrimeSkillId in ZoneActiveSkillBarNotifyS2C instead of a Greatsword combo variant
            uint staffPrimeId = LibertyCore.World.Handlers.EquipmentAndWeaponHandler.ResolveActivePrimeSkillId(session, embeddedRepo);
            uint staffPrimeVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, staffPrimeId);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(staffPrimeId, staffPrimeVariant)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> staffLmbFrames = DrainUnpacked(outbound);
            ZoneActiveSkillBarNotify staffBar = ZoneActiveSkillBarNotify.Parser.ParseFrom(staffLmbFrames.First(f => f.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C).Payload.Span);
            Assert(staffBar.Entries.Any(e => e.SkillId == staffPrimeId && e.EquippedVariantOrFlag == 1897384560u),
                $"Slot-0 Staff LMB must keep Staff PrimeSkillId ({staffPrimeId}) and queue next chain variant BasicAttack_2 (1897384560) in 0x12346878, got {staffBar.Entries.FirstOrDefault()?.EquippedVariantOrFlag}");

            // 2. Sequential Slot-0 Hotbar 1-2 casts must emit distinct radial CooldownFeatureIds (120 then 122)
            (_, List<uint> staffButtons, _) = equipHandler.ResolveWeaponHotbarFromCatalog("Staff");
            uint staffHb1Base = staffButtons[0];
            uint staffHb1Variant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, staffHb1Base);
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;
            session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
            session.AutoAttackEngagedUtc = DateTimeOffset.MinValue;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(staffHb1Base, staffHb1Variant)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> hb1Frames = DrainUnpacked(outbound);
            int hb1Feat = ZoneTutorialFeatureUnlockNotify.Parser.ParseFrom(hb1Frames.First(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C).Payload.Span).Entries[0].FeatureId;
            Assert(hb1Feat == 120, $"Slot-0 Hotbar 1 must emit FeatureId=120, got {hb1Feat}");

            uint staffHb2Base = staffButtons[1];
            uint staffHb2Variant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, staffHb2Base);
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;
            session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(staffHb2Base, staffHb2Variant)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> hb2Frames = DrainUnpacked(outbound);
            int hb2Feat = ZoneTutorialFeatureUnlockNotify.Parser.ParseFrom(hb2Frames.First(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C).Payload.Span).Entries[0].FeatureId;
            Assert(hb2Feat == 122, $"Slot-0 Hotbar 2 must emit distinct FeatureId=122, got {hb2Feat}");

            // 3. Swapped-slot Greatsword in Slot 1 must use Greatsword LMB combo chain (1895908316 -> 1896825994) and Slot-1 FeatureId=140
            session.ActiveWeaponSlot = 1;
            session.AutoAttackComboStep = 0;
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;
            session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
            session.AutoAttackEngagedUtc = DateTimeOffset.MinValue;
            session.AutoAttackBlockedUntilUtc = DateTimeOffset.MinValue;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, BasicCastPayload()), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> gsLmbFrames = DrainUnpacked(outbound);
            uint gsCastHash = ZoneEntityCombatStateNotify.Parser.ParseFrom(gsLmbFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C).Payload.Span).StateHash;
            ZoneActiveSkillBarNotify gsBar = ZoneActiveSkillBarNotify.Parser.ParseFrom(gsLmbFrames.First(f => f.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C).Payload.Span);
            Assert(gsCastHash == 1895908316u && gsBar.Entries.Any(e => e.EquippedVariantOrFlag == 1896825994u),
                $"Slot-1 Greatsword LMB must cast Hit0 (1895908316) & queue Hit1 (1896825994), got cast={gsCastHash}");

            (_, List<uint> gsButtons, _) = equipHandler.ResolveWeaponHotbarFromCatalog("Greatsword");
            uint gsHb1Base = gsButtons[0];
            uint gsHb1Variant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, gsHb1Base);
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;
            session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
            session.AutoAttackEngagedUtc = DateTimeOffset.MinValue;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(gsHb1Base, gsHb1Variant)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> gsHb1Frames = DrainUnpacked(outbound);
            int gsHb1Feat = ZoneTutorialFeatureUnlockNotify.Parser.ParseFrom(gsHb1Frames.First(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C).Payload.Span).Entries[0].FeatureId;
            Assert(gsHb1Feat == 140, $"Slot-1 Greatsword Hotbar 1 must emit Slot-1 FeatureId=140, got {gsHb1Feat}");

            int[] slot1FeatureIds = [140, 142, 148, 152];
            for (int slotBtnIdx = 1; slotBtnIdx < gsButtons.Count && slotBtnIdx < slot1FeatureIds.Length; slotBtnIdx++)
            {
                Assert(LibertyCore.World.Handlers.EquipmentAndWeaponHandler.ResolveHotbarCooldownFeatureId(1, slotBtnIdx) == slot1FeatureIds[slotBtnIdx],
                    $"Slot-1 Hotbar {slotBtnIdx + 1} must map to FeatureId={slot1FeatureIds[slotBtnIdx]}");
                uint gsBtnBase = gsButtons[slotBtnIdx];
                uint gsBtnVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, gsBtnBase);
                session.ActionLockUntilUtc = DateTimeOffset.MinValue;
                session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
                session.AutoAttackEngagedUtc = DateTimeOffset.MinValue;
                session.InfiniteMp = true;
                wolf!.CurrentHp = 200000;
                await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, CastPayload(gsBtnBase, gsBtnVariant)), outbound.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> gsBtnFrames = DrainUnpacked(outbound);
                int gsBtnFeat = ZoneTutorialFeatureUnlockNotify.Parser.ParseFrom(gsBtnFrames.First(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C).Payload.Span).Entries[0].FeatureId;
                Assert(gsBtnFeat == slot1FeatureIds[slotBtnIdx], $"Slot-1 Greatsword Hotbar {slotBtnIdx + 1} must emit FeatureId={slot1FeatureIds[slotBtnIdx]}, got {gsBtnFeat}");
            }
        });

        await RunTestAsync("49. Open World (20212) 10-Hub Laslan Streaming (Starlight, Nesting, Turayne, Carmine, Fonos) & Solisium Mainland Promotion", async () =>
        {
            Assert(WorldPacketRouter.OpenWorldLaslanHubs.Length == 10,
                $"Expected 10 OpenWorldLaslanHubs, got {WorldPacketRouter.OpenWorldLaslanHubs.Length}");

            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, new WorldCommandChannel(), embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000049UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                HasPlaintextPosition = true
            };

            // 1. Starlight Observatory (LA_ChallengerShelter): 3 friendly stationary Resistance NPCs
            session.X = WorldPacketRouter.StarlightObservatoryHubCenter.X;
            session.Y = WorldPacketRouter.StarlightObservatoryHubCenter.Y;
            session.Z = WorldPacketRouter.StarlightObservatoryHubCenter.Z;
            int starlightSpawned = await router.EnsureOpenWorldHubPopulatedAsync(session, outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(starlightSpawned == 3, $"Expected 3 friendly Starlight Observatory NPCs, got {starlightSpawned}");
            List<NpcRuntimeState> starlightNpcs = session.SpawnedNpcs.Values.Where(n => n.NpcTemplateId is 2010072 or 2010073 or 2010074).ToList();
            Assert(starlightNpcs.Count == 3 && starlightNpcs.All(n => !n.IsHostile && n.PatrolWaypoints.Count == 0),
                "Starlight Observatory Resistance NPCs must be non-hostile and stationary");

            // 2. Fonos Basin (LA_PhonosSettlement): 4 hostile patrolling Orcs
            session.X = WorldPacketRouter.FonosBasinHubCenter.X;
            session.Y = WorldPacketRouter.FonosBasinHubCenter.Y;
            session.Z = WorldPacketRouter.FonosBasinHubCenter.Z;
            int fonosSpawned = await router.EnsureOpenWorldHubPopulatedAsync(session, outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(fonosSpawned == 4, $"Expected 4 hostile Fonos Basin Orcs, got {fonosSpawned}");
            List<NpcRuntimeState> fonosNpcs = session.SpawnedNpcs.Values.Where(n => n.NpcTemplateId is 1000012 or 1000013 or 1000014 or 1000015).ToList();
            Assert(fonosNpcs.Count == 4 && fonosNpcs.All(n => n.IsHostile && n.PatrolWaypoints.Count == 2),
                "Fonos Basin Orcs must be hostile with 2-point patrols");

            // 3. Coordinate classifier guards origin & Whispering Island while promoting wider Solisium mainland
            Assert(!WorldPacketRouter.IsOpenWorldLaslanCoordinates(0.0f, 0.0f),
                "Origin (0, 0) must not classify as Solisium Open World");
            Assert(!WorldPacketRouter.IsOpenWorldLaslanCoordinates(-865000.0f, 635000.0f),
                "Whispering Island coordinates must not classify as Solisium Open World");
            Assert(WorldPacketRouter.IsOpenWorldLaslanCoordinates(WorldPacketRouter.FonosBasinHubCenter.X, WorldPacketRouter.FonosBasinHubCenter.Y),
                "Fonos Basin coordinates must classify as Solisium Open World");
            Assert(WorldPacketRouter.IsOpenWorldLaslanCoordinates(-194940.0f, 634999.0f),
                "Stonegard mainland coordinates must classify as Solisium Open World");
            Assert(WorldPacketRouter.IsOpenWorldLaslanCoordinates(-275281.4f, 376282.0f),
                "Talandre Herba Village coordinates must classify as Solisium Open World");
        });

        await RunTestAsync("50. Open World (20212) Safe Waypoint Arrival Perimeter (Hostile Camps Never Insta-Aggro On Spawn)", async () =>
        {
            // 1. Every hostile hunting camp spawn offset must sit outside 1500cm (safe from 1200cm aggro) and within 1800cm pull range
            foreach (OpenWorldHubDefinition hub in WorldPacketRouter.OpenWorldLaslanHubs.Where(h => h.IsHostile))
            {
                foreach ((int npcId, float ox, float oy) in hub.Spawns)
                {
                    float dist = MathF.Sqrt((ox * ox) + (oy * oy));
                    Assert(dist is >= 1500.0f and <= 1800.0f,
                        $"Hostile hub {hub.HubName} NPC {npcId} offset ({ox}, {oy}) dist={dist:F1}cm must be within [1500, 1800] cm");
                }
            }

            // 2. Spawning LA_BlackhowlPlains with player standing at waypoint pillar must NOT insta-aggro
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var sim = new WorldSimulationEngine(NullLogger<WorldSimulationEngine>.Instance, worldOptions, cmdChannel, new AoiGrid(worldOptions), new WorldSessionRegistry(), embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000050UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                X = WorldPacketRouter.BlackhowlWolfCampCenter.X,
                Y = WorldPacketRouter.BlackhowlWolfCampCenter.Y,
                Z = WorldPacketRouter.BlackhowlWolfCampCenter.Z,
                AnchorX = WorldPacketRouter.BlackhowlWolfCampCenter.X,
                AnchorY = WorldPacketRouter.BlackhowlWolfCampCenter.Y,
                AnchorZ = WorldPacketRouter.BlackhowlWolfCampCenter.Z,
                HasPlaintextPosition = true
            };

            int spawned = await router.EnsureOpenWorldHubPopulatedAsync(session, outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(spawned == 4, $"Expected 4 Blackhowl wolves, got {spawned}");

            DateTimeOffset now = DateTimeOffset.UtcNow;
            InvokeStepTutorialNpcAi(sim, session, outbound.Writer, now);
            IReadOnlyList<RawPacketFrame> pillarFrames = DrainUnpacked(outbound);
            Assert(session.SpawnedNpcs.Values.All(n => !n.IsAggroed) && !pillarFrames.Any(f => f.Opcode == WorldOpcodes.ZoneTargetSelectNotifyS2C),
                "Standing at the Blackhowl waypoint pillar must NOT insta-aggro newly spawned wolves");

            // 3. Approaching within 600cm of a wolf engages aggro normally
            NpcRuntimeState firstWolf = session.SpawnedNpcs.Values.First(n => n.IsHostile);
            session.X = firstWolf.X - 600.0f;
            session.Y = firstWolf.Y;
            session.Z = firstWolf.Z;
            InvokeStepTutorialNpcAi(sim, session, outbound.Writer, now.AddSeconds(1));
            IReadOnlyList<RawPacketFrame> nearFrames = DrainUnpacked(outbound);
            Assert(firstWolf.IsAggroed && nearFrames.Any(f => f.Opcode == WorldOpcodes.ZoneTargetSelectNotifyS2C),
                "Approaching within 600cm of a Blackhowl wolf must aggro normally");
        });

        await RunTestAsync("51. Open World (20212) No NPC Streaming/AI During Map-Transition Loading Screen (Invisible Mob Fix)", async () =>
        {
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000051UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                KeyExchangeCompleted = true,
                CutsceneCompleted = true,
                PostSpawnUnlocked = true,
                X = WorldPacketRouter.BlackhowlWolfCampCenter.X,
                Y = WorldPacketRouter.BlackhowlWolfCampCenter.Y,
                Z = WorldPacketRouter.BlackhowlWolfCampCenter.Z,
                AnchorX = WorldPacketRouter.BlackhowlWolfCampCenter.X,
                AnchorY = WorldPacketRouter.BlackhowlWolfCampCenter.Y,
                AnchorZ = WorldPacketRouter.BlackhowlWolfCampCenter.Z,
                HasPlaintextPosition = true
            };
            Assert(WorldSimulationEngine.IsSessionReadyForSimulation(session),
                "Open World session with PostSpawnUnlocked must be ready for simulation");

            // Same-zone named teleport = real map transition: loading screen begins, simulation must pause.
            await router.TriggerMapTransitionAsync(session, WorldPacketRouter.OpenWorldZoneId, outbound.Writer, CancellationToken.None,
                WorldPacketRouter.BlackhowlWolfCampCenter.X, WorldPacketRouter.BlackhowlWolfCampCenter.Y, WorldPacketRouter.BlackhowlWolfCampCenter.Z);
            DrainUnpacked(outbound);
            Assert(!session.PostSpawnUnlocked && session.SpawnedNpcs.Count == 0,
                "Map transition must clear spawned NPCs and PostSpawnUnlocked");
            Assert(!WorldSimulationEngine.IsSessionReadyForSimulation(session),
                "Open World session must NOT simulate (stream hubs / run NPC AI) while the client is on the loading screen");

            session.PostSpawnUnlocked = true;
            Assert(WorldSimulationEngine.IsSessionReadyForSimulation(session),
                "Open World session must resume simulation once the client confirmed map load");

            // Tutorial behavior unchanged.
            var tutorial = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                ZoneId = WorldPacketRouter.TutorialZoneId,
                KeyExchangeCompleted = true,
                CutsceneCompleted = true,
                PostSpawnUnlocked = false
            };
            Assert(WorldSimulationEngine.IsSessionReadyForSimulation(tutorial),
                "Tutorial (20202) simulation gating must remain unchanged");
        });

        await RunTestAsync("52. Open World (20212) ZoneNpcSpawnNotify ZigZag (sint32) Wire Encoding for Catalog NPCs & Retail PCAP Parity", async () =>
        {
            await Task.CompletedTask;
            (int CatalogId, int ExpectedWireId)[] catalogCases =
            [
                (1000022, 2000044),
                (1020022, 2040044),
                (2010063, 4020126),
                (2010057, 4020114)
            ];
            foreach ((int catalogId, int expectedWireId) in catalogCases)
            {
                var catNpc = new NpcRuntimeState
                {
                    EntityId = 26910000UL + (ulong)catalogId,
                    NpcTemplateId = catalogId,
                    MaxHp = 2600,
                    CurrentHp = 2600
                };
                ZoneNpcSpawnNotify notify = WorldPacketRouter.BuildNpcSpawnNotify(catNpc);
                Assert(notify.NpcTemplateId == expectedWireId && notify.ZoneNpcId == expectedWireId,
                    $"Catalog NPC {catalogId} must ZigZag-encode to {expectedWireId} on the wire (got NpcTemplateId={notify.NpcTemplateId}, ZoneNpcId={notify.ZoneNpcId})");
            }

            int[] retailWireIds = [2020018, 2020020, 20060008, 4020202, 20280360];
            foreach (int wireId in retailWireIds)
            {
                var retailNpc = new NpcRuntimeState
                {
                    EntityId = 26420702UL,
                    NpcTemplateId = wireId,
                    MaxHp = 2600,
                    CurrentHp = 2600
                };
                ZoneNpcSpawnNotify notify = WorldPacketRouter.BuildNpcSpawnNotify(retailNpc);
                Assert(notify.NpcTemplateId == wireId && notify.ZoneNpcId == wireId,
                    $"Retail PCAP wire ID {wireId} must remain unchanged (got {notify.NpcTemplateId}/{notify.ZoneNpcId})");
            }

            var explicitWireNpc = new NpcRuntimeState
            {
                EntityId = 26999999UL,
                NpcTemplateId = 2000044,
                IsWireEncodedNpcId = true,
                MaxHp = 2600,
                CurrentHp = 2600
            };
            ZoneNpcSpawnNotify explicitNotify = WorldPacketRouter.BuildNpcSpawnNotify(explicitWireNpc);
            Assert(explicitNotify.NpcTemplateId == 2000044 && explicitNotify.ZoneNpcId == 2000044,
                "Explicit IsWireEncodedNpcId=true NPC must not be double-encoded");
        });

        await RunTestAsync("53. Kastleton Fountain (Prop=60648) Spawn & Both Retail Interactive Actions (kastleton.pcapng)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                EntityId = 20000099UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                KeyExchangeCompleted = true,
                CutsceneCompleted = true,
                PostSpawnUnlocked = true,
                HasPlaintextPosition = true,
                X = WorldPacketRouter.KastletonFountainPos.X + 200.0f,
                Y = WorldPacketRouter.KastletonFountainPos.Y,
                Z = WorldPacketRouter.KastletonFountainPos.Z
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            // 1. Proximity streaming spawns Fountain prop 60648 via 0x12346F77 (155B)
            List<RawPacketFrame> streamBatch = [];
            WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(session, embeddedRepo, streamBatch);
            Assert(session.KastletonFountainSpawned &&
                   streamBatch.Any(f => f.Opcode == WorldOpcodes.ZonePropSpawnNotifyS2C && f.Payload.Length == 155),
                "Kastleton proximity streaming must emit the verified 155B 0x12346F77 Fountain spawn");

            // 2. C2S 0x12347178 & 0x1234717A advertise both interactive actions (1000028 + 1000027)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract1C2S, new byte[4]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> p1 = DrainUnpacked(outbound);
            Assert(p1.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract1S2C && f.Payload.Length == 32),
                "0x12347178 near Fountain must return 32B 0x12347179 advertising both actions");

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract2C2S, new byte[4]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> p2 = DrainUnpacked(outbound);
            Assert(p2.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract2S2C && f.Payload.Length >= 32),
                "0x1234717A near Fountain must return 0x1234717B with both actions");

            // 3. Action 1 (1000027 -> SkillHash 1935621388u, TimerA=10000, 5.0s channel -> kOn -> 3.0s -> kOff)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract3C2S, new byte[] { 1 }), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> a1Start = DrainUnpacked(outbound);
            ZoneEntityCombatStateNotify a1Cast = ZoneEntityCombatStateNotify.Parser.ParseFrom(
                a1Start.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C).Payload.Span);
            Assert(a1Cast.StateHash == WorldPacketRouter.FountainAction1SkillHash && a1Cast.TimerA == 10000 &&
                   a1Start.Any(f => f.Opcode == WorldOpcodes.ZonePropChannelStartS2C),
                "Fountain Action 1 must start SkillHash=1935621388u (TimerA=10000) + 0x12344462 channel");

            DateTimeOffset tComplete1 = session.KastletonFountainChannelCompleteAtUtc!.Value.AddMilliseconds(50);
            WorldPacketRouter.StepKastletonFountainLocked(session, outbound.Writer, tComplete1);
            IReadOnlyList<RawPacketFrame> a1Done = DrainUnpacked(outbound);
            Assert(session.KastletonFountainActive &&
                   a1Done.Any(f => f.Opcode == WorldOpcodes.ZonePropChannelCompleteS2C) &&
                   a1Done.Any(f => f.Opcode == WorldOpcodes.ZonePropStateNotifyS2C &&
                       ZonePropStateNotify.Parser.ParseFrom(f.Payload.Span).StateName == "FOS_Toggle_Fountain_001_kOn"),
                "Completing Fountain Action 1 must emit 0x12344463 + FOS_Toggle_Fountain_001_kOn");

            DateTimeOffset tReset1 = session.KastletonFountainResetOffAtUtc!.Value.AddMilliseconds(50);
            WorldPacketRouter.StepKastletonFountainLocked(session, outbound.Writer, tReset1);
            IReadOnlyList<RawPacketFrame> a1Off = DrainUnpacked(outbound);
            Assert(!session.KastletonFountainActive &&
                   a1Off.Any(f => f.Opcode == WorldOpcodes.ZonePropStateNotifyS2C &&
                       ZonePropStateNotify.Parser.ParseFrom(f.Payload.Span).StateName == "FOS_Toggle_Fountain_001_kOff"),
                "Fountain must reset to FOS_Toggle_Fountain_001_kOff after 3.0s");

            // 4. Action 2 (1000028 -> SkillHash 1935293958u, TimerA=6000, 3.0s channel -> kOn -> 3.0s -> kOff)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract3C2S, new byte[] { 2 }), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> a2Start = DrainUnpacked(outbound);
            ZoneEntityCombatStateNotify a2Cast = ZoneEntityCombatStateNotify.Parser.ParseFrom(
                a2Start.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C).Payload.Span);
            Assert(a2Cast.StateHash == WorldPacketRouter.FountainAction2SkillHash && a2Cast.TimerA == 6000 &&
                   a2Start.Any(f => f.Opcode == WorldOpcodes.ZonePropChannelStartS2C),
                "Fountain Action 2 must start SkillHash=1935293958u (TimerA=6000) + 0x12344462 channel");

            DateTimeOffset tComplete2 = session.KastletonFountainChannelCompleteAtUtc!.Value.AddMilliseconds(50);
            WorldPacketRouter.StepKastletonFountainLocked(session, outbound.Writer, tComplete2);
            IReadOnlyList<RawPacketFrame> a2Done = DrainUnpacked(outbound);
            Assert(session.KastletonFountainActive &&
                   a2Done.Any(f => f.Opcode == WorldOpcodes.ZonePropChannelCompleteS2C) &&
                   a2Done.Any(f => f.Opcode == WorldOpcodes.ZonePropStateNotifyS2C &&
                       ZonePropStateNotify.Parser.ParseFrom(f.Payload.Span).StateName == "FOS_Toggle_Fountain_001_kOn"),
                "Completing Fountain Action 2 must emit 0x12344463 + FOS_Toggle_Fountain_001_kOn");
        });

        await RunTestAsync("54. Kastleton Blue Teleporters (Waypoints GD_B01/GD_A06, TSP_Portal & Blue Grapple Pitons)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);

            // 1. Enter Kastleton Town near Waypoint Stone GD_B01 (-463530, 570140, -50030)
            var session = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                EntityId = 20000100UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                KeyExchangeCompleted = true,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                PostSpawnUnlocked = true,
                HasPlaintextPosition = true,
                X = -463530.0f,
                Y = 570140.0f,
                Z = -50030.0f
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            List<RawPacketFrame> spawnBatch = [];
            WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(session, embeddedRepo, spawnBatch);
            Assert(session.SpawnedKastletonProps.Contains(WorldPacketRouter.KastletonWaypointTownEntityId),
                "Kastleton Town Blue Waypoint Stone (Prop=58834, GD_B01) must stream in Zone 20212");
            Assert(session.SpawnedNpcs.Count >= 100,
                $"Expected >= 100 Kastleton NPCs/mobs streamed near Kastleton Town, got {session.SpawnedNpcs.Count}");
            Assert(spawnBatch.Any(f => f.Opcode == WorldOpcodes.ZonePropSpawnNotifyS2C),
                "Must emit 0x12346F77 prop spawn frames for Kastleton blue teleporters & hooks");

            // 2. Interact with Kastleton Town Waypoint (0x12347178 -> 7A -> 7C) -> teleports to Blackhowl Plains Waypoint GD_A06
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract1C2S, new byte[4]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> wp1 = DrainUnpacked(outbound);
            Assert(wp1.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract1S2C &&
                                System.Text.Encoding.ASCII.GetString(f.Payload.Span).Contains("Open_Base_GD_B01")),
                "Waypoint GD_B01 0x12347178 must return retail 0x12347179 prompt with Open_Base_GD_B01");

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract2C2S, new byte[4]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> wp2 = DrainUnpacked(outbound);
            Assert(wp2.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract2S2C &&
                                System.Text.Encoding.ASCII.GetString(f.Payload.Span).Contains("Open_Base_GD_B01")),
                "Waypoint GD_B01 0x1234717A must return 0x1234717B with Open_Base_GD_B01");

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract3C2S, new byte[8]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> wp3 = DrainUnpacked(outbound);
            Assert(session.UnlockedKastletonWaypoints.Contains(WorldPacketRouter.KastletonWaypointTownEntityId),
                "Completing Waypoint interaction must record GD_B01 in UnlockedKastletonWaypoints");
            Assert(wp3.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract3S2C) &&
                   wp3.Any(f => f.Opcode == WorldOpcodes.ZoneEntityWarpNotifyS2C) &&
                   wp3.Any(f => f.Opcode == WorldOpcodes.ZoneEscapeWarpNotifyS2C) &&
                   wp3.Any(f => f.Opcode == WorldOpcodes.ZoneEscapeTeleportTriggerS2C),
                "Waypoint teleport must emit 0x1234717D + 0x12347A31 + 0x12347A6C + 0x12344432");
            Assert(MathF.Abs(session.X - (-431991.1f)) < 1.0f && MathF.Abs(session.Y - 565476.9f) < 1.0f,
                $"Waypoint GD_B01 must teleport player to GD_A06 (-431991.1, 565476.9), got ({session.X:F1}, {session.Y:F1})");
            Assert(session.SpawnedKastletonProps.Contains(WorldPacketRouter.KastletonWaypointEastEntityId) &&
                   session.SpawnedKastletonProps.Contains(WorldPacketRouter.KastletonBluePortalEntityId),
                "Arriving at GD_A06 must immediately stream Waypoint GD_A06 (118802) and Blue Portal TSP_Portal (5706)");

            // 3. Interact with Blue Portal (Prop=5706, FOS_ShiftGear_TSP_Portal_kStateA) -> teleports back to Kastleton Town
            session.CurrentTargetEntityId = WorldPacketRouter.KastletonBluePortalEntityId;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract3C2S, new byte[8]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> portalFrames = DrainUnpacked(outbound);
            Assert(portalFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityWarpNotifyS2C) &&
                   MathF.Abs(session.X - (-463530.0f)) < 1.0f && MathF.Abs(session.Y - 570140.0f) < 1.0f,
                $"Blue Portal 5706 must teleport player back to Kastleton Town (-463530, 570140), got ({session.X:F1}, {session.Y:F1})");

            // 4. Press F (0x12347173 ZoneHookInteractC2S) on Blue Grapple Piton (Prop=73312, FOS_Hook_higher) -> zips to perch
            session.X = -459231.7f;
            session.Y = 562697.8f;
            session.Z = -48850.0f;
            session.CurrentTargetEntityId = 73312UL;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneHookInteractC2S, new byte[4]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> hookFrames = DrainUnpacked(outbound);
            Assert(hookFrames.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract3S2C) &&
                   hookFrames.Any(f => f.Opcode == WorldOpcodes.ZonePropChannelStartS2C) &&
                   hookFrames.Any(f => f.Opcode == WorldOpcodes.ZoneSkillExecSyncNotifyS2C),
                "Blue Grapple Piton 0x12347173 must emit 0x1234717D + 0x12344462 + 0x1234446E");
            ZoneEntityCombatStateNotify hookCast = ZoneEntityCombatStateNotify.Parser.ParseFrom(
                hookFrames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C).Payload.Span);
            Assert(hookCast.StateHash == WorldPacketRouter.HookHigherSkillHash &&
                   MathF.Abs(session.Z - (-48350.6f + 120.0f)) < 1.0f,
                $"FOS_Hook_higher must cast SkillHash={WorldPacketRouter.HookHigherSkillHash} and zip player to Z={-48350.6f + 120.0f:F1} (got {session.Z:F1})");
        });

        await RunTestAsync("55. Talandre (Herba Village) NPCs, Waypoint L04_B01 & 3 Pairs of Blue Teleporters (talandre.pcapng)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);

            // 1. Spawn in Herba Village near Waypoint L04_B01 (-267882.7, 365414.2, -26865.0)
            var session = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                EntityId = 20000101UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                KeyExchangeCompleted = true,
                CutsceneCompleted = true,
                PostSpawnUnlocked = true,
                HasPlaintextPosition = true,
                X = -267882.7f,
                Y = 365414.2f,
                Z = -26865.0f
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            List<RawPacketFrame> spawnBatch = [];
            WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(session, embeddedRepo, spawnBatch);
            Assert(session.SpawnedNpcs.Count >= 200,
                $"Expected >= 200 Talandre/Herba NPCs & monsters streamed from world_npcs.json, got {session.SpawnedNpcs.Count}");
            Assert(session.SpawnedKastletonProps.Contains(WorldPacketRouter.TalandreWaypointHerbaEntityId) &&
                   session.SpawnedKastletonProps.Contains(WorldPacketRouter.HerbaTeleporter001UpperEntityId) &&
                   session.SpawnedKastletonProps.Contains(WorldPacketRouter.HerbaTeleporter001LowerEntityId) &&
                   session.SpawnedKastletonProps.Contains(WorldPacketRouter.HerbaTeleporter002UpperEntityId) &&
                   session.SpawnedKastletonProps.Contains(WorldPacketRouter.HerbaTeleporter002LowerEntityId) &&
                   session.SpawnedKastletonProps.Contains(WorldPacketRouter.HerbaTeleporter003NorthEntityId) &&
                   session.SpawnedKastletonProps.Contains(WorldPacketRouter.HerbaTeleporter003WestEntityId),
                "Herba Village streaming must spawn Waypoint L04_B01 (101244) and all 6 Herba Blue Teleporters (001/002/003_WP)");

            // 2. Use Herba Blue Teleporter Pair 2 Upper (100640) -> verifies exact retail 18B 0x12347179 & teleports to 100824
            session.CurrentTargetEntityId = WorldPacketRouter.HerbaTeleporter002UpperEntityId;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract1C2S, new byte[4]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> tp1 = DrainUnpacked(outbound);
            string tp1Hex = Convert.ToHexString(tp1.First(f => f.Opcode == WorldOpcodes.ZonePropInteract1S2C).Payload.Span);
            Assert(tp1Hex == "10A092062A0C08E19F4910DEF59982071A00",
                $"Herba Blue Teleporter 100640 0x12347179 must match retail [5844] hex, got {tp1Hex}");

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract2C2S, new byte[4]), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract3C2S, new byte[9]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> tp3 = DrainUnpacked(outbound);
            ZoneEscapeWarpNotify warpNotify = ZoneEscapeWarpNotify.Parser.ParseFrom(
                tp3.First(f => f.Opcode == WorldOpcodes.ZoneEscapeWarpNotifyS2C).Payload.Span);
            Assert(warpNotify.Reason == 11u &&
                   MathF.Abs(session.X - (-284973.1f)) < 1.0f && MathF.Abs(session.Y - 371358.7f) < 1.0f,
                $"Herba Teleporter 100640 must warp with Reason=11 to 100824 (-284973.1, 371358.7), got Reason={warpNotify.Reason} ({session.X:F1}, {session.Y:F1})");

            // 3. Use Herba Waypoint Stone L04_B01 (101244) -> verifies Open_Base_L04_B01 & teleports to Kastleton Town
            session.CurrentTargetEntityId = WorldPacketRouter.TalandreWaypointHerbaEntityId;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract1C2S, new byte[4]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> wp1 = DrainUnpacked(outbound);
            Assert(wp1.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract1S2C &&
                                System.Text.Encoding.ASCII.GetString(f.Payload.Span).Contains("Open_Base_L04_B01")),
                "Herba Waypoint L04_B01 must return retail 0x12347179 prompt with Open_Base_L04_B01");

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract3C2S, new byte[8]), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(MathF.Abs(session.X - (-463530.0f)) < 1.0f && MathF.Abs(session.Y - 570140.0f) < 1.0f,
                $"Herba Waypoint L04_B01 must teleport player to Kastleton Town (-463530, 570140), got ({session.X:F1}, {session.Y:F1})");
        });

        await RunTestAsync("56. Flying / Glide Morph (Jump + Shift 0x12347A54 -> 6FD6/6F36/7A55, Flight Sync 7A57 & Land 7A34)", async () =>
        {
            (WorldPacketRouter router, _, WorldSessionState session, Channel<RawPacketFrame> outbound, _) =
                await CreateEnteredTutorialSessionAsync();

            session.ZoneId = WorldPacketRouter.OpenWorldZoneId;
            session.X = -267882.7f;
            session.Y = 365414.2f;
            session.Z = -26865.0f;
            session.HasPlaintextPosition = true;

            // 1. Activate Dash Morph first, then jump off a high ledge and press Shift (C2S 0x12347A54)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMorphActivateC2S, new byte[21]), outbound.Writer, CancellationToken.None);
            Assert(session.IsMorphed && !session.IsGlideMorphed, "Dash Morph must set IsMorphed=true, IsGlideMorphed=false");
            DrainUnpacked(outbound);

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneGlideStartC2S, new byte[45]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> takeoff = DrainUnpacked(outbound);
            Assert(session.IsGlideMorphed && session.IsMorphed && MathF.Abs(session.MoveSpeed - 650.0f) < 0.1f,
                $"Glide Morph takeoff must set IsGlideMorphed=true and MoveSpeed=650 (got {session.MoveSpeed})");
            Assert(takeoff.Any(f => f.Opcode == WorldOpcodes.ZoneGlidePhysicsNotifyS2C && f.Payload.Length == 38),
                "Glide takeoff must emit 38B 0x12346FD6 glide physics notify");
            Assert(takeoff.Any(f => f.Opcode == WorldOpcodes.ZoneGlideStartAckS2C && f.Payload.Length >= 70),
                "Glide takeoff must emit 0x12347A55 glide start ack");
            RawPacketFrame xformFrame = takeoff.First(f => f.Opcode == WorldOpcodes.ZoneMorphTransformNotifyS2C);
            ZoneMorphTransformNotify xform = ZoneMorphTransformNotify.Parser.ParseFrom(xformFrame.Payload.Span);
            Assert(xform.MorphId == 1000402u && xform.Flag6 == 1,
                $"Glide takeoff 0x12346F36 must use EquippedGlideMorphId=1000402u, got {xform.MorphId}");

            // 2. Mid-air flight movement sync (C2S 0x12347A57) must succeed cleanly without cancelling glide
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneGlideMoveSyncC2S, new byte[45]), outbound.Writer, CancellationToken.None);
            Assert(session.IsGlideMorphed && DrainUnpacked(outbound).Count == 0,
                "Mid-air 0x12347A57 must keep IsGlideMorphed=true and not echo back");

            // 3. Landing (C2S 0x12347A34) must emit 0x12347A4A + 0x12346F72 (6008) + 0x12346FD6 (0B) + 0x12346F36 (Human=2)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneGlideLandC2S, new byte[85]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> land = DrainUnpacked(outbound);
            Assert(!session.IsGlideMorphed && !session.IsMorphed && MathF.Abs(session.MoveSpeed - 600.0f) < 0.1f,
                "Glide landing must reset IsGlideMorphed/IsMorphed to false and MoveSpeed to 600");
            Assert(land.Any(f => f.Opcode == WorldOpcodes.ZoneGlideEndNotifyS2C) &&
                   land.Any(f => f.Opcode == WorldOpcodes.ZoneGlidePhysicsNotifyS2C && f.Payload.Length == 0) &&
                   land.Any(f => f.Opcode == WorldOpcodes.ZoneFeatureUnlockNotifyS2C &&
                       ZoneTutorialFeatureUnlockNotify.Parser.ParseFrom(f.Payload.Span).Entries.Any(e => e.FeatureId == 6008)) &&
                   land.Any(f => f.Opcode == WorldOpcodes.ZoneMorphTransformNotifyS2C &&
                       ZoneMorphTransformNotify.Parser.ParseFrom(f.Payload.Span).MorphId == 2u),
                "Glide landing must emit 0x12347A4A + FeatureId=6008 cooldown + 0B 0x12346FD6 + Human 0x12346F36");

            // 4. Mid-air manual cancel via 0x12344441 must also cleanly exit Glide Morph
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneGlideStartC2S, new byte[45]), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMorphCancelC2S, new byte[21]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> cancel = DrainUnpacked(outbound);
            Assert(!session.IsGlideMorphed &&
                   cancel.Any(f => f.Opcode == WorldOpcodes.ZoneMorphCancelAckS2C) &&
                   cancel.Any(f => f.Opcode == WorldOpcodes.ZoneGlideEndNotifyS2C) &&
                   cancel.Any(f => f.Opcode == WorldOpcodes.ZoneGlidePhysicsNotifyS2C && f.Payload.Length == 0),
                "Mid-air 0x12344441 cancel must emit 0x12344442 + 0x12347A4A + 0B 0x12346FD6");
        });

        await RunTestAsync("57. Kastleton Friendly vs Hostile NPC Separation & Retail Patrol AI (kastleton.pcapng)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var aoiGrid = new AoiGrid(worldOptions);
            var sessions = new WorldSessionRegistry();
            var sim = new WorldSimulationEngine(
                NullLogger<WorldSimulationEngine>.Instance,
                worldOptions,
                cmdChannel,
                aoiGrid,
                sessions,
                embeddedRepo);

            // 1. Kastleton Town: verify friendly NPCs patrol smoothly without ever aggroing, and training dummies are non-hostile
            var townSession = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                EntityId = 20000102UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                KeyExchangeCompleted = true,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                PostSpawnUnlocked = true,
                HasPlaintextPosition = true,
                X = -463530.0f,
                Y = 570140.0f,
                Z = -50030.0f
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            List<RawPacketFrame> townBatch = [];
            WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(townSession, embeddedRepo, townBatch);

            List<NpcRuntimeState> friendlyPatrollers = townSession.SpawnedNpcs.Values
                .Where(n => !n.IsHostile && n.PatrolWaypoints.Count >= 2)
                .ToList();
            Assert(friendlyPatrollers.Count >= 30,
                $"Expected >= 30 friendly Kastleton NPCs with retail patrol paths, got {friendlyPatrollers.Count}");
            Assert(townSession.SpawnedNpcs.Values.Where(n => n.MaxHp >= 1_000_000).All(n => !n.IsHostile),
                "Kastleton training dummies (MaxHp >= 1,000,000) must be non-hostile and never aggro");
            Assert(townSession.SpawnedNpcs.Values.All(n => n.NpcTemplateId is not (20020102 or 20020104 or 20020106)),
                "Temporary player-summoned Solia remote NPCs (10010051/10010052/10010053) must not be baked into static Kastleton spawns");
            ZoneNpcSpawnNotify friendlySpawnPkt = WorldPacketRouter.BuildNpcSpawnNotify(friendlyPatrollers[0]);
            Assert(friendlySpawnPkt.Level == 88 && friendlySpawnPkt.UnknownField36 == 1 && friendlySpawnPkt.ActorStates19.Count == 2 &&
                   townBatch.Any(f => f.Opcode == WorldOpcodes.ZonePropStateFlagsNotifyS2C) &&
                   !townBatch.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract1S2C),
                $"Friendly Kastleton NPC spawn must set #27=88 (Friendly), #36=1, 2 peaceful #19 states & 0x12346F69 flags without spamming 0x12347179 on spawn (got #27={friendlySpawnPkt.Level}, #36={friendlySpawnPkt.UnknownField36}, #19={friendlySpawnPkt.ActorStates19.Count})");
            // Retail parity (kastleton.pcapng / chatnoticeboard.pcapng): interactable town NPCs carry states
            // 1887206080 + 1905368854 and an explicitly present empty #9 (wire bytes 4A 00); without them 'F' never fires 0x1234717C.
            static uint ReadStateHash(ByteString state)
            {
                var cis = new CodedInputStream(state.ToByteArray());
                return cis.ReadTag() == 8 ? cis.ReadUInt32() : 0u;
            }

            uint[] friendlyStateHashes = friendlySpawnPkt.ActorStates19.Select(ReadStateHash).ToArray();
            byte[] friendlyWire = friendlySpawnPkt.ToByteArray();
            Assert(friendlyStateHashes.SequenceEqual([WorldPacketRouter.FriendlyNpcStateBase, WorldPacketRouter.FriendlyNpcStateInteractable]) &&
                   friendlyStateHashes[0] == 1887206080u && friendlyStateHashes[1] == 1905368854u &&
                   friendlySpawnPkt.HasEmpty9 && friendlyWire.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x4A, 0x00]) >= 0,
                $"Friendly NPC spawn must carry retail states 1887206080+1905368854 and wire-present empty #9 (got [{string.Join(",", friendlyStateHashes)}], HasEmpty9={friendlySpawnPkt.HasEmpty9})");
            Assert(LibertyCore.World.Handlers.TutorialDirector.BuildOpenWorldContentsOpenSnapshot().Payload.Length >= 2700 &&
                   WorldPacketRouter.BuildPlayerFlagsNotify(townSession.EntityId).Length >= 14 &&
                   WorldPacketRouter.BuildFriendlyNpcInteract1Payload(friendlyPatrollers[0].EntityId, null) is { Length: > 10 },
                "Open World TLContentsOpen snapshot (0x12340168), player 0x12346F69 faction flags, and on-demand friendly NPC 0x12347179 prompt must be valid");
            Assert(townSession.KastletonFountainSpawned &&
                   townSession.SpawnedKastletonProps.Contains(WorldPacketRouter.KastletonWaypointTownEntityId) &&
                   townSession.SpawnedKastletonProps.Contains(WorldPacketRouter.KastletonWaypointEastEntityId) &&
                   townSession.SpawnedKastletonProps.Contains(WorldPacketRouter.KastletonBluePortalEntityId),
                "Kastleton town spawn must stream Fountain (60648) and all Kastleton blue teleporters (GD_B01, GD_A06, TSP_Portal) within 600m");

            // Stand right next to a patrolling friendly NPC and tick AI -> must walk with 0x12347A78 only (even ZigZag Heading & Speed) and NEVER aggro
            NpcRuntimeState friendlyNpc = friendlyPatrollers[0];
            townSession.X = friendlyNpc.X + 80.0f;
            townSession.Y = friendlyNpc.Y;
            townSession.Z = friendlyNpc.Z;
            float startX = friendlyNpc.X, startY = friendlyNpc.Y;
            DateTimeOffset t = DateTimeOffset.UtcNow;
            for (int step = 0; step < 4; step++)
            {
                t = t.AddMilliseconds(550);
                InvokeStepTutorialNpcAi(sim, townSession, outbound.Writer, t);
            }
            IReadOnlyList<RawPacketFrame> friendlyFrames = DrainUnpacked(outbound);
            float friendlyMoved = MathF.Sqrt(((friendlyNpc.X - startX) * (friendlyNpc.X - startX)) + ((friendlyNpc.Y - startY) * (friendlyNpc.Y - startY)));
            List<ZoneMoveSyncBroadcast> friendlyMoveSyncs = friendlyFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneMoveSyncS2C)
                .Select(f => ZoneMoveSyncBroadcast.Parser.ParseFrom(f.Payload.Span))
                .Where(m => m.EntityId == friendlyNpc.EntityId)
                .ToList();
            Assert(friendlyMoved > 50.0f &&
                   friendlyMoveSyncs.Count >= 2 &&
                   !friendlyFrames.Any(f => f.Opcode == WorldOpcodes.ZoneNpcMoveToNotifyS2C) &&
                   friendlyMoveSyncs.All(m => (m.State.Heading & 1u) == 0u && (m.Speed & 1u) == 0u),
                $"Friendly Kastleton NPC {friendlyNpc.EntityId} must walk via 0x12347A78 only with even ZigZag Heading & Speed (moved={friendlyMoved:F1}cm, syncs={friendlyMoveSyncs.Count})");
            Assert(!friendlyNpc.IsAggroed && friendlyNpc.AiState == NpcAiState.Idle,
                "Friendly Kastleton NPC must NEVER aggro or enter combat even when player stands 80cm away");

            // 2. Kastleton Outskirts (GD_A06): verify hostile monsters patrol when distant and aggro when approached
            var fieldSession = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                EntityId = 20000103UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                KeyExchangeCompleted = true,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                PostSpawnUnlocked = true,
                HasPlaintextPosition = true,
                X = -431991.1f,
                Y = 565476.9f,
                Z = -48696.8f
            };
            List<RawPacketFrame> fieldBatch = [];
            WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(fieldSession, embeddedRepo, fieldBatch);

            List<NpcRuntimeState> hostilePatrollers = fieldSession.SpawnedNpcs.Values
                .Where(n => n.IsHostile && n.PatrolWaypoints.Count >= 2)
                .ToList();
            Assert(hostilePatrollers.Count >= 50,
                $"Expected >= 50 hostile Kastleton monsters with retail patrol paths, got {hostilePatrollers.Count}");

            NpcRuntimeState hostileMob = hostilePatrollers[0];
            ZoneNpcSpawnNotify hostileSpawnPkt = WorldPacketRouter.BuildNpcSpawnNotify(hostileMob);
            Assert(hostileSpawnPkt.Level == 116 && hostileSpawnPkt.ActorStates19.Count == 1,
                $"Hostile Kastleton monster spawn must set #27=116 (Hostile) & 1 combat #19 state (got #27={hostileSpawnPkt.Level}, #19={hostileSpawnPkt.ActorStates19.Count})");
            // Place player outside aggro range (3000cm) but within 150m patrol AoI -> must patrol without aggroing
            fieldSession.X = hostileMob.X + 3000.0f;
            fieldSession.Y = hostileMob.Y;
            fieldSession.Z = hostileMob.Z;
            float mobStartX = hostileMob.X, mobStartY = hostileMob.Y;
            for (int step = 0; step < 4; step++)
            {
                t = t.AddMilliseconds(550);
                InvokeStepTutorialNpcAi(sim, fieldSession, outbound.Writer, t);
            }
            DrainUnpacked(outbound);
            float mobPatrolMoved = MathF.Sqrt(((hostileMob.X - mobStartX) * (hostileMob.X - mobStartX)) + ((hostileMob.Y - mobStartY) * (hostileMob.Y - mobStartY)));
            Assert(mobPatrolMoved > 40.0f && !hostileMob.IsAggroed,
                $"Hostile Kastleton monster {hostileMob.EntityId} must patrol when player is outside aggro range (moved={mobPatrolMoved:F1}cm)");

            // Move player into aggro range (400cm) -> hostile monster must aggro & emit 0x12346F2E
            fieldSession.X = hostileMob.X + 400.0f;
            fieldSession.Y = hostileMob.Y;
            fieldSession.Z = hostileMob.Z;
            t = t.AddMilliseconds(300);
            InvokeStepTutorialNpcAi(sim, fieldSession, outbound.Writer, t);
            IReadOnlyList<RawPacketFrame> aggroFrames = DrainUnpacked(outbound);
            Assert(hostileMob.IsAggroed && aggroFrames.Any(f => f.Opcode == WorldOpcodes.ZoneTargetSelectNotifyS2C),
                "Hostile Kastleton monster must aggro and emit 0x12346F2E when player enters aggro range");
        });

        await RunTestAsync("58. Talandre (Herba Village) Friendly NPC Spawn Flags & Retail Patrol AI (talandre.pcapng)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var aoiGrid = new AoiGrid(worldOptions);
            var sessions = new WorldSessionRegistry();
            var sim = new WorldSimulationEngine(
                NullLogger<WorldSimulationEngine>.Instance,
                worldOptions,
                cmdChannel,
                aoiGrid,
                sessions,
                embeddedRepo);

            var herbaSession = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                EntityId = 20000104UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                KeyExchangeCompleted = true,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                PostSpawnUnlocked = true,
                HasPlaintextPosition = true,
                X = -267882.7f,
                Y = 365414.2f,
                Z = -26865.0f
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            List<RawPacketFrame> herbaBatch = [];
            WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(herbaSession, embeddedRepo, herbaBatch);

            List<NpcRuntimeState> herbaPatrollers = herbaSession.SpawnedNpcs.Values
                .Where(n => !n.IsHostile && n.PatrolWaypoints.Count >= 2)
                .ToList();
            Assert(herbaSession.SpawnedNpcs.Values.All(n => !n.IsHostile),
                "All Talandre Herba Village NPCs must spawn as friendly (IsHostile=false)");
            Assert(herbaSession.SpawnedNpcs.Values.All(n => n.NpcTemplateId is not (20020102 or 20020104 or 20020106)),
                "Temporary player-summoned Solia remote NPCs must not be baked into static Talandre spawns");
            Assert(herbaPatrollers.Count >= 100,
                $"Expected >= 100 friendly Talandre NPCs with retail patrol paths, got {herbaPatrollers.Count}");
            ZoneNpcSpawnNotify herbaSpawnPkt = WorldPacketRouter.BuildNpcSpawnNotify(herbaPatrollers[0]);
            Assert(herbaSpawnPkt.Level == 88 && herbaSpawnPkt.ActorStates19.Count == 2 &&
                   herbaBatch.Any(f => f.Opcode == WorldOpcodes.ZonePropStateFlagsNotifyS2C &&
                       Convert.ToHexString(f.Payload.Span).Contains("28E202")),
                "Talandre Herba friendly NPC spawn must set #27=88, 2 peaceful #19 states & Talandre 0x12346F69 (#5=354) flags");

            // Stand right next to a patrolling Herba NPC and tick AI -> must walk via 0x12347A78 only (even ZigZag Heading & Speed) and NEVER aggro
            NpcRuntimeState herbaNpc = herbaPatrollers[0];
            herbaSession.X = herbaNpc.X + 80.0f;
            herbaSession.Y = herbaNpc.Y;
            herbaSession.Z = herbaNpc.Z;
            float startX = herbaNpc.X, startY = herbaNpc.Y;
            DateTimeOffset t = DateTimeOffset.UtcNow;
            for (int step = 0; step < 4; step++)
            {
                t = t.AddMilliseconds(550);
                InvokeStepTutorialNpcAi(sim, herbaSession, outbound.Writer, t);
            }
            IReadOnlyList<RawPacketFrame> herbaFrames = DrainUnpacked(outbound);
            float moved = MathF.Sqrt(((herbaNpc.X - startX) * (herbaNpc.X - startX)) + ((herbaNpc.Y - startY) * (herbaNpc.Y - startY)));
            List<ZoneMoveSyncBroadcast> herbaMoveSyncs = herbaFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneMoveSyncS2C)
                .Select(f => ZoneMoveSyncBroadcast.Parser.ParseFrom(f.Payload.Span))
                .Where(m => m.EntityId == herbaNpc.EntityId)
                .ToList();
            Assert(moved > 50.0f &&
                   herbaMoveSyncs.Count >= 2 &&
                   !herbaFrames.Any(f => f.Opcode == WorldOpcodes.ZoneNpcMoveToNotifyS2C) &&
                   herbaMoveSyncs.All(m => (m.State.Heading & 1u) == 0u && (m.Speed & 1u) == 0u),
                $"Talandre Herba NPC {herbaNpc.EntityId} must walk via 0x12347A78 only with even ZigZag Heading & Speed (moved={moved:F1}cm, syncs={herbaMoveSyncs.Count})");
            Assert(!herbaNpc.IsAggroed && herbaNpc.AiState == NpcAiState.Idle,
                "Talandre Herba friendly NPC must NEVER aggro or enter combat");
        });

        await RunTestAsync("59. Minimap Icons, TLTerritoryFog Exploration Bitfield & Solisium MapId 20000", async () =>
        {
            await Task.CompletedTask;
            var mapCat = LibertyCore.World.OpenWorld.MapExplorationCatalog.Instance;
            Assert(mapCat.SolisiumMapId == 10000 && mapCat.SolisiumWireMapId == 20000u,
                $"Expected SolisiumMapId=10000 / Wire=20000, got {mapCat.SolisiumMapId}/{mapCat.SolisiumWireMapId}");
            Assert(mapCat.RegionsByUid.Count >= 200 && mapCat.WaypointCount >= 190 && mapCat.MapIconTotal >= 2500,
                $"Expected >=200 TLTerritoryFog regions, >=190 waypoints, >=2500 TLMapIcon entries (got {mapCat.RegionsByUid.Count}/{mapCat.WaypointCount}/{mapCat.MapIconTotal})");

            // Verify ResolveWireMapId maps Solisium Mainland (Kastleton/Herba) to 20000 (TLMap[10000]) and Whispering Island to 20212 (TLMap[10106])
            Assert(WorldPacketRouter.ResolveWireMapId(WorldPacketRouter.OpenWorldZoneId, -463530.0f) == 20000u,
                "Kastleton (-463530) must resolve to Solisium wire MapId 20000 (TLMap[10000])");
            Assert(WorldPacketRouter.ResolveWireMapId(WorldPacketRouter.OpenWorldZoneId, -267882.7f) == 20000u,
                "Talandre Herba Village (-267882.7) must resolve to Solisium wire MapId 20000 (TLMap[10000])");
            Assert(WorldPacketRouter.ResolveWireMapId(WorldPacketRouter.OpenWorldZoneId, -881360.25f) == 20212u,
                "Whispering Island (-881360.25) must stay on wire MapId 20212 (TLMap[10106])");

            // Verify #85 exploration bitfield reveals Kastleton (UID=15), Golden Rye (UID=6), and Herba Village (UID=69)
            Assert(mapCat.RegionsByKey.TryGetValue("Open_Base_GD_B01", out var kastletonFog) && kastletonFog.Uid == 15,
                "Open_Base_GD_B01 (Kastleton) must exist in map_exploration.json with UID=15");
            Assert(mapCat.RegionsByKey.TryGetValue("Open_Base_L04_B01", out var herbaFog) && herbaFog.Uid == 69,
                "Open_Base_L04_B01 (Herba Village) must exist in map_exploration.json with UID=69");
            byte[] bits85 = mapCat.BuildExplorationBitfield();
            Assert(bits85.Length == 128 &&
                   LibertyCore.World.OpenWorld.MapExplorationCatalog.IsFogBitSet(bits85, 15) &&
                   LibertyCore.World.OpenWorld.MapExplorationCatalog.IsFogBitSet(bits85, 6) &&
                   LibertyCore.World.OpenWorld.MapExplorationCatalog.IsFogBitSet(bits85, 69),
                "Exploration bitfield #85 must be 128B with Kastleton (15), Golden Rye (6), and Herba Village (69) revealed");
        });

        await RunTestAsync("60. Decoded C2S 0x12344473 Cast Proto Target Routing", async () =>
        {
            (WorldPacketRouter router, _, WorldSessionState session, Channel<RawPacketFrame> outbound, _) =
                await CreateEnteredTutorialSessionAsync();
            NpcRuntimeState firstMob = session.SpawnedNpcs.Values.First(n => n.NpcTemplateId == 2020018);
            session.X = firstMob.X - 180.0f;
            session.Y = firstMob.Y;
            session.Z = firstMob.Z;
            session.HasPlaintextPosition = true;
            session.CurrentTargetEntityId = 777001UL; // stale target; cast payload #9 must override it

            // Plaintext C2S frame keeps this test independent of the transport cipher implementation.
            byte[] plainCast = CastPayload(1897769536u, 1912351328u, firstMob.EntityId);
            ZoneActionOrSkillCastRequest decoded = ZoneActionOrSkillCastRequest.Parser.ParseFrom(plainCast);
            Assert(decoded.BaseSkillHash == 1897769536u && decoded.SkillHash == 1912351328u && decoded.TargetEntityId == firstMob.EntityId,
                $"Cast proto mismatch: base={decoded.BaseSkillHash} skill={decoded.SkillHash} target={decoded.TargetEntityId}");

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, plainCast), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> castFrames = DrainUnpacked(outbound);
            RawPacketFrame? combatNotify = castFrames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C);
            Assert(combatNotify is not null &&
                   ZoneEntityCombatStateNotify.Parser.ParseFrom(combatNotify.Value.Payload.Span).StateHash == 1912351328u,
                "Decoded cast must execute Valiant Brawl (0x12344474 StateHash=1912351328)");
            Assert(session.CurrentTargetEntityId == firstMob.EntityId,
                $"Cast #9 target must override stale session target, got {session.CurrentTargetEntityId}");
        });

        await RunTestAsync("74. Zone SRP Ticket Secret + RC4 C2S Stream Decrypt", async () =>
        {
            // Client-side SRP-6a: choose private a, build fixed 128-byte LE A blob, and send a real ZoneEnterRequest.
            BigInteger a = new BigInteger(0x123456789ABCDEFUL);
            BigInteger aPub = BigInteger.ModPow(ClientTransportCrypto.G, a, ClientTransportCrypto.N);
            byte[] aBeRaw = aPub.ToByteArray(isUnsigned: true, isBigEndian: true);
            byte[] aBe = new byte[128];
            aBeRaw.CopyTo(aBe, 128 - aBeRaw.Length);
            byte[] serA = aBe.Reverse().ToArray();
            byte[] clientEnvelope = new byte[4 + 128];
            BinaryPrimitives.WriteUInt32LittleEndian(clientEnvelope, 128u);
            serA.CopyTo(clientEnvelope, 4);
            byte[] clientBlobAscii = Encoding.ASCII.GetBytes(Convert.ToBase64String(clientEnvelope));
            const string ticketSecret = "7E7ABEBF-FAD0-4058-846E-22483AF736C5";

            var charRepo = new InMemoryCharacterRepository();
            var gameData = new InMemoryGameDataRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, gameData);
            var session = new WorldSessionState(Guid.NewGuid(), 11000);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            byte[] enterReq = new ZoneEnterRequest
            {
                SessionLabel = "Vaelor",
                ClientKeyBlob = ByteString.CopyFrom(clientBlobAscii),
                Ticket = new GateWorldTransferTicket { TransferTicket = ticketSecret }
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> enterFrames = DrainUnpacked(outbound);
            RawPacketFrame? keyExchangeFrame = enterFrames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneEnterKeyExchangeS2C);
            Assert(keyExchangeFrame is not null && session.KeyExchangeCompleted && session.C2SDecrypt is not null,
                "ZoneEnterRequest must complete the SRP handshake and install the C2S RC4 stream");
            if (keyExchangeFrame is null)
            {
                return;
            }

            ZoneEnterKeyExchange keyExchange = ZoneEnterKeyExchange.Parser.ParseFrom(keyExchangeFrame.Value.Payload.Span);
            byte[] serverEnvelope = Convert.FromBase64String(Encoding.ASCII.GetString(keyExchange.ServerKeyBlob.Span));
            Assert(serverEnvelope.Length == 132 && BinaryPrimitives.ReadUInt32LittleEndian(serverEnvelope) == 128u,
                $"Server key blob must be base64(LE32(128)+128B), got {serverEnvelope.Length}B");
            byte[] serB = serverEnvelope[4..];
            byte[] bBe = serB.Reverse().ToArray();
            BigInteger bPub = new BigInteger(bBe, isUnsigned: true, isBigEndian: true);

            // Client-side SRP shared secret: S = (B - k*g^x)^(a + u*x) mod N; KDF must match the server key.
            BigInteger x = ClientTransportCrypto.ComputeX(ticketSecret);
            BigInteger u = ClientTransportCrypto.ComputeU(serA, serB);
            BigInteger kv = BigInteger.Remainder(
                ClientTransportCrypto.K * BigInteger.ModPow(ClientTransportCrypto.G, x, ClientTransportCrypto.N),
                ClientTransportCrypto.N);
            BigInteger baseVal = (bPub - kv) % ClientTransportCrypto.N;
            if (baseVal < 0)
            {
                baseVal += ClientTransportCrypto.N;
            }

            BigInteger shared = BigInteger.ModPow(baseVal, a + (u * x), ClientTransportCrypto.N);
            byte[] clientKey = ClientTransportCrypto.DeriveKey(shared);
            Assert(clientKey.Length == 64, $"SRP handshake must derive 64-byte RC4 key, got {clientKey.Length}");
            BigInteger wrongShared = BigInteger.ModPow(baseVal, a + (u * x) + BigInteger.One, ClientTransportCrypto.N);
            Assert(!ClientTransportCrypto.DeriveKey(wrongShared).SequenceEqual(clientKey),
                "Wrong SRP shared secret must derive a different RC4 key");

            var engine = new WorldTcpServerEngine(
                NullLogger<WorldTcpServerEngine>.Instance,
                Options.Create(new WorldOptions()),
                router,
                charRepo,
                new WorldCommandChannel());
            MethodInfo decryptMethod = typeof(WorldTcpServerEngine).GetMethod("DecryptClientFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;

            byte[] plainFirst = Encoding.UTF8.GetBytes("LibertyCore RC4 test frame one");
            byte[] plainSecond = Encoding.UTF8.GetBytes("LibertyCore RC4 test frame two");
            byte[] wireFirst = plainFirst.ToArray();
            byte[] wireSecond = plainSecond.ToArray();
            var clientCipher = new Rc4State(clientKey);
            clientCipher.Process(wireFirst);
            clientCipher.Process(wireSecond);
            Assert(!wireFirst.SequenceEqual(plainFirst), "Client RC4 encryption must change frame bytes");

            RawPacketFrame decFirst = (RawPacketFrame)decryptMethod.Invoke(engine, [session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, wireFirst)])!;
            RawPacketFrame decSecond = (RawPacketFrame)decryptMethod.Invoke(engine, [session, new RawPacketFrame(WorldOpcodes.ZoneSkillTriggerC2S, wireSecond)])!;
            Assert(decFirst.Payload.Span.SequenceEqual(plainFirst) && decSecond.Payload.Span.SequenceEqual(plainSecond),
                "Continuous RC4 C2S stream decryption must recover both consecutive frames using the handshake-derived key");

            byte[] plainSliced = Encoding.UTF8.GetBytes("LibertyCore RC4 sliced frame three");
            byte[] wireSliced = plainSliced.ToArray();
            clientCipher.Process(wireSliced);
            byte[] padded = new byte[wireSliced.Length + 8];
            wireSliced.CopyTo(padded, 3);
            RawPacketFrame decSliced = (RawPacketFrame)decryptMethod.Invoke(engine, [session, new RawPacketFrame(WorldOpcodes.ZoneSkillTriggerC2S, new ReadOnlyMemory<byte>(padded, 3, wireSliced.Length))])!;
            Assert(decSliced.Payload.Length == wireSliced.Length && decSliced.Payload.Span.SequenceEqual(plainSliced),
                "Sliced C2S payload must decrypt in place and return only the slice");

            // ZoneEnterRequest is plaintext and must bypass RC4 without consuming the client keystream.
            byte[] plainZoneEnterMarker = Encoding.UTF8.GetBytes("ZoneEnterRequest must bypass RC4");
            RawPacketFrame bypassed = (RawPacketFrame)decryptMethod.Invoke(engine, [session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, plainZoneEnterMarker)])!;
            Assert(bypassed.Payload.Span.SequenceEqual(plainZoneEnterMarker),
                "ZoneEnterRequest must bypass RC4 decryption");
            byte[] plainAfterBypass = Encoding.UTF8.GetBytes("LibertyCore RC4 frame after bypass");
            byte[] wireAfterBypass = plainAfterBypass.ToArray();
            clientCipher.Process(wireAfterBypass);
            RawPacketFrame decAfterBypass = (RawPacketFrame)decryptMethod.Invoke(engine, [session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, wireAfterBypass)])!;
            Assert(decAfterBypass.Payload.Span.SequenceEqual(plainAfterBypass),
                "ZoneEnterRequest bypass must not consume the client RC4 keystream");

            // A new ZoneEnterRequest resets the cipher and installs a fresh RC4 state for the new handshake.
            Rc4State? oldDecrypt = session.C2SDecrypt;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(session.C2SDecrypt is not null && !ReferenceEquals(session.C2SDecrypt, oldDecrypt),
                "A new ZoneEnterRequest must reset and reinstall the C2S RC4 cipher");
        });

        await RunTestAsync("61. Kastleton Outskirts Hostile Monsters (140 Captured Mobs, 600m AoI, Hostile 0x12346F69 & Patrol AI)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);
            var sim = new WorldSimulationEngine(NullLogger<WorldSimulationEngine>.Instance, worldOptions, cmdChannel, new AoiGrid(worldOptions), new WorldSessionRegistry(), embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000061UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                X = -463530.0f,
                Y = 570140.0f,
                Z = -49760.0f,
                AnchorX = -463530.0f,
                AnchorY = 570140.0f,
                AnchorZ = -49760.0f,
                HasPlaintextPosition = false // Matches live encrypted C2S walking from Kastleton Waypoint
            };

            int spawned = await router.EnsureOpenWorldHubPopulatedAsync(session, outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> spawnFrames = DrainUnpacked(outbound);

            List<NpcRuntimeState> hostileMobs = session.SpawnedNpcs.Values.Where(n => n.IsHostile).ToList();
            Assert(hostileMobs.Count == 140,
                $"Expected all 140 captured Kastleton outskirts monsters to stream within 600m, got {hostileMobs.Count} (total spawned={spawned})");

            // Verify all 4 captured monster families (Horn Insect, Flyer Insect, Scarecrow, Flyer Insect 003)
            HashSet<int> catalogIds = hostileMobs.Select(n => n.IsWireEncodedNpcId ? (n.NpcTemplateId >> 1) : n.NpcTemplateId).ToHashSet();
            Assert(catalogIds.Contains(1020043) && catalogIds.Contains(9990059) && catalogIds.Contains(1020186) && catalogIds.Contains(9999990),
                $"Expected all 4 Kastleton outskirts monster templates (1020043/9990059/1020186/9999990), got [{string.Join(", ", catalogIds)}]");

            // Verify hostile 0x12346F68 (#27=116) & hostile 0x12346F69 (20 01 28 74 30 01) flags emitted for every monster
            byte[] hostileFlagsSuffix = Convert.FromHexString("200128743001");
            int hostileFlagsCount = spawnFrames.Count(f =>
                f.Opcode == WorldOpcodes.ZonePropStateFlagsNotifyS2C &&
                f.Payload.Length >= hostileFlagsSuffix.Length &&
                f.Payload.Span[^hostileFlagsSuffix.Length..].SequenceEqual(hostileFlagsSuffix));
            Assert(hostileFlagsCount == 140,
                $"Expected 140 hostile 0x12346F69 flag frames (200128743001), got {hostileFlagsCount}");

            // Verify a distant patrolling outskirts monster (> 300m from Kastleton Waypoint) patrols cleanly via 0x12347A78
            NpcRuntimeState distantMob = hostileMobs.First(n =>
            {
                float dx = n.X - session.AnchorX;
                float dy = n.Y - session.AnchorY;
                return n.PatrolWaypoints.Count >= 2 && ((dx * dx) + (dy * dy)) > 30_000.0f * 30_000.0f;
            });
            float startX = distantMob.X;
            float startY = distantMob.Y;
            DateTimeOffset t0 = DateTimeOffset.UtcNow;
            for (int tick = 0; tick < 4; tick++)
            {
                InvokeStepTutorialNpcAi(sim, session, outbound.Writer, t0.AddMilliseconds(tick * 600));
            }

            IReadOnlyList<RawPacketFrame> patrolFrames = DrainUnpacked(outbound);
            float moved = MathF.Sqrt(((distantMob.X - startX) * (distantMob.X - startX)) + ((distantMob.Y - startY) * (distantMob.Y - startY)));
            List<ZoneMoveSyncBroadcast> mobSyncs = patrolFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneMoveSyncS2C)
                .Select(f => ZoneMoveSyncBroadcast.Parser.ParseFrom(f.Payload.Span))
                .Where(m => m.EntityId == distantMob.EntityId)
                .ToList();
            Assert(moved > 50.0f && mobSyncs.Count >= 2 && mobSyncs.All(m => (m.State.Heading & 1u) == 0u && (m.Speed & 1u) == 0u),
                $"Distant Kastleton outskirts monster {distantMob.EntityId} (>300m) must patrol smoothly via 0x12347A78 (moved={moved:F1}cm, syncs={mobSyncs.Count})");
        });

        await RunTestAsync("62. Retail Monster Death Effect Timing (0x12346F6D Immediate -> 0x12346F7B Deferred 8.3s Corpse Dissolve)", async () =>
        {
            (WorldPacketRouter _, WorldSimulationEngine sim, WorldSessionState session, Channel<RawPacketFrame> outbound, _) =
                await CreateEnteredTutorialSessionAsync();

            NpcRuntimeState mob = session.SpawnedNpcs.Values.First(n => n.IsHostile);
            mob.CurrentHp = 10;
            DateTimeOffset t0 = DateTimeOffset.UtcNow;
            session.PendingPlayerHits.Add(new PendingPlayerSkillImpact
            {
                TargetEntityId = mob.EntityId,
                SkillHash = 1912351328u,
                EffectId = 1912351328u,
                CastSequence = 12,
                RawDamage = 500,
                ReactionFlags = 70,
                HitTimeMs = 300,
                DueAtUtc = t0,
                ExecSyncDueAtUtc = t0,
                ExecSyncSent = true,
                IsFinalHitOfCast = true,
                CooldownFeatureId = 0,
                ActionSlot3 = 1
            });

            // 1. Killing blow at t=0ms must emit DeathState + Remove + HostileStateRemove + KillCredit WITHOUT instant Despawn
            InvokeStepPendingPlayerHits(sim, session, outbound.Writer, t0);
            IReadOnlyList<RawPacketFrame> killFrames = DrainUnpacked(outbound);
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneNpcDeathStateNotifyS2C),
                "Monster kill must emit 0x12346F6D (ZoneNpcDeathStateNotifyS2C) at t=0ms");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityRemoveNotifyS2C),
                "Monster kill must emit 0x12346F18 (ZoneEntityRemoveNotifyS2C) at t=0ms");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneNpcKillCreditNotifyS2C),
                "Monster kill must emit 0x12346F55 (ZoneNpcKillCreditNotifyS2C) at t=0ms");
            Assert(killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneActorStateRemoveNotifyS2C &&
                                       ZoneActorStateRemoveNotify.Parser.ParseFrom(f.Payload.Span).StateHash == 1905467286u),
                "Monster kill must clear monster hostile actor state 1905467286u via 0x12344A7C at t=0ms");
            Assert(!killFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityDespawnNotifyS2C),
                "Monster kill must NOT emit 0x12346F7B immediately at t=0ms (would cut off UE4 death animation & dissolve VFX)");

            // 2. At t=+5s corpse is still playing death/dissolve animation (no 0x12346F7B yet)
            InvokeStepPendingPlayerHits(sim, session, outbound.Writer, t0.AddSeconds(5));
            IReadOnlyList<RawPacketFrame> midFrames = DrainUnpacked(outbound);
            Assert(!midFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityDespawnNotifyS2C),
                "Corpse must remain alive at t=+5s so death animation and dissolve VFX complete");

            // 3. At t=+8.3s retail corpse despawn fires 0x12346F7B (Reason2=1, Reason3=1)
            InvokeStepPendingPlayerHits(sim, session, outbound.Writer, t0 + LibertyCore.World.Handlers.CombatAndSkillEngine.RetailCorpseDespawnDelay);
            IReadOnlyList<RawPacketFrame> despawnFrames = DrainUnpacked(outbound);
            RawPacketFrame despawnFrame = despawnFrames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneEntityDespawnNotifyS2C);
            Assert(despawnFrame.Opcode == WorldOpcodes.ZoneEntityDespawnNotifyS2C,
                "Deferred 0x12346F7B corpse despawn must fire at t=+8.3s");
            ZoneEntityDespawnNotify despawn = ZoneEntityDespawnNotify.Parser.ParseFrom(despawnFrame.Payload.Span);
            Assert(despawn.EntityId == mob.EntityId && despawn.Reason2 == 1 && despawn.Reason3 == 1,
                $"Expected deferred despawn for Entity={mob.EntityId} with Reason2=1/Reason3=1, got Entity={despawn.EntityId} R2={despawn.Reason2} R3={despawn.Reason3}");
            Assert(session.PendingCorpseDespawns.Count == 0, "PendingCorpseDespawns queue must be empty after despawn fires");
        });

        await RunTestAsync("63. Full Map Exploration Bitfield, Waypoint F-Interaction & 0x12347A30 Waypoint Fast-Travel", async () =>
        {
            // 1. Verify MapExplorationCatalog reveals all explorable Solisium & Talandre regions (Bases, Fields, Open Dungeons, Castle, Portal Areas, Ruins)
            var mapCat = LibertyCore.World.OpenWorld.MapExplorationCatalog.Instance;
            byte[] bits85 = mapCat.BuildExplorationBitfield();
            int revealedOpenRegions = mapCat.RegionsByUid.Values.Count(r =>
                LibertyCore.World.OpenWorld.MapExplorationCatalog.IsExplorableOpenWorldRegion(r.Key) &&
                LibertyCore.World.OpenWorld.MapExplorationCatalog.IsFogBitSet(bits85, r.Uid));
            Assert(revealedOpenRegions >= 90,
                $"Expected >=90 explorable Solisium/Talandre fog regions revealed in #85, got {revealedOpenRegions}");

            // 2. Verify Waypoint Stone F-interaction works even when a stale hostile mob target is still set and walking is encrypted
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, new WorldCommandChannel(), embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000063UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                X = -463530.0f,
                Y = 570140.0f,
                Z = -50030.0f,
                AnchorX = -463530.0f,
                AnchorY = 570140.0f,
                AnchorZ = -50030.0f,
                HasPlaintextPosition = false,
                CurrentTargetEntityId = 99999999UL // Stale mob target must NOT block Waypoint F-interaction
            };

            await router.EnsureOpenWorldHubPopulatedAsync(session, outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract1C2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract2C2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZonePropInteract3C2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> wpFrames = DrainUnpacked(outbound);
            Assert(wpFrames.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract1S2C) &&
                   wpFrames.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract2S2C) &&
                   wpFrames.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract3S2C) &&
                   wpFrames.Any(f => f.Opcode == WorldOpcodes.ZonePropStateNotifyS2C) &&
                   wpFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityWarpNotifyS2C) &&
                   wpFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEscapeWarpNotifyS2C),
                "Waypoint Stone F-interaction (7178->717A->717C) must emit prompts, state notify, and teleport warp even with stale mob target");
            Assert(session.UnlockedKastletonWaypoints.Contains(WorldPacketRouter.KastletonWaypointTownEntityId) &&
                   session.DiscoveredFogUids.Contains(15),
                "Interacting with Kastleton Town Waypoint must record unlocked waypoint and discovered fog UID=15");

            // 3. Verify 0x12347A30 (ZoneEntityWarpRequestC2S) with a teleports.json Waypoint TeleportId (28915888 = TL_HerbaVillage) warps & streams destination hub
            byte[] warpPayload;
            using (var ms = new MemoryStream(16))
            {
                using (var cos = new CodedOutputStream(ms, leaveOpen: true))
                {
                    cos.WriteTag(1, WireFormat.WireType.Varint);
                    cos.WriteUInt32(28915888u); // TL_HerbaVillage in teleports.json
                }
                warpPayload = ms.ToArray();
            }

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEntityWarpRequestC2S, warpPayload), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> mapWarpFrames = DrainUnpacked(outbound);
            Assert(MathF.Abs(session.X - (-275281.38f)) < 5.0f && MathF.Abs(session.Y - 376281.97f) < 5.0f,
                $"0x12347A30 Waypoint fast-travel must warp to TL_HerbaVillage (-275281.38, 376281.97), got ({session.X:F2}, {session.Y:F2})");
            Assert(mapWarpFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityWarpNotifyS2C) &&
                   mapWarpFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEscapeWarpNotifyS2C) &&
                   mapWarpFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEscapeTeleportTriggerS2C),
                "0x12347A30 Open World Waypoint fast-travel must emit 0x12347A31 + 0x12347A6C + 0x12344432");
            Assert(session.DiscoveredFogUids.Contains(69) &&
                   session.SpawnedKastletonProps.Contains(WorldPacketRouter.TalandreWaypointHerbaEntityId),
                "Warping to TL_HerbaVillage must discover Herba fog UID=69 and stream Herba Village Waypoint prop");
        });

        await RunTestAsync("64. Open World Mob AI Out-of-Range Guard & Evade Reset When Player Walks Away (Encrypted Movement)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var cmdChannel = new WorldCommandChannel();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var sim = new WorldSimulationEngine(NullLogger<WorldSimulationEngine>.Instance, worldOptions, cmdChannel, new AoiGrid(worldOptions), new WorldSessionRegistry(), embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000064UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveCutsceneName = string.Empty,
                X = -437040.0f,
                Y = 559805.0f,
                Z = -48242.0f,
                AnchorX = -437040.0f,
                AnchorY = 559805.0f,
                AnchorZ = -48242.0f,
                HasPlaintextPosition = false,
                EncryptedStepsWithoutCast = 3,
                EncryptedMoveCreditCm = 800.0f,
                LastMovePacketUtc = DateTimeOffset.UtcNow.AddSeconds(-10) // Stopped walking 10s ago
            };

            var mob = new NpcRuntimeState
            {
                EntityId = 99000064UL,
                NpcTemplateId = 1020043,
                MaxHp = 866,
                CurrentHp = 866,
                IsHostile = true,
                AggroRangeCm = 1200.0f,
                X = -437000.0f,
                Y = 559805.0f,
                Z = -48242.0f,
                HomeX = -437000.0f,
                HomeY = 559805.0f,
                HomeZ = -48242.0f
            };
            session.SpawnedNpcs[mob.EntityId] = mob;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            InvokeStepTutorialNpcAi(sim, session, outbound.Writer, now);
            IReadOnlyList<RawPacketFrame> staleFrames = DrainUnpacked(outbound);
            Assert(!mob.IsAggroed && !staleFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C),
                "Mob near stale encrypted Anchor must NOT proximity-aggro or attack player after walking away");

            // Already-aggroed mob away from home must evade back home once player walks beyond leash credit (EncryptedStepsWithoutCast >= 4)
            mob.X = mob.HomeX + 500.0f;
            mob.IsAggroed = true;
            mob.AiState = NpcAiState.Chase;
            session.EncryptedStepsWithoutCast = 5;
            session.EncryptedMoveCreditCm = 1500.0f;
            InvokeStepTutorialNpcAi(sim, session, outbound.Writer, now.AddSeconds(1));
            DrainUnpacked(outbound);
            Assert(!mob.IsAggroed && mob.AiState == NpcAiState.Evade,
                $"Aggroed open-world mob must transition to Evade when player walks away, got Aggro={mob.IsAggroed} State={mob.AiState}");
        });

        await RunTestAsync("65. No RMB Weapon Swap (0x12347D81) & Active Weapon Skill Bar Glow (#4=1) + Visual Sync (0x1234165C/5B)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, new WorldCommandChannel(), embeddedRepo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            var session = new WorldSessionState(Guid.NewGuid(), 11003)
            {
                EntityId = 20000065UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                ActiveWeaponSlot = 0
            };
            session.Equipment =
            [
                new CharacterEquipmentEntity { CharacterId = 1, EquipSlot = 7, ItemGuid = 55500007L, ItemTemplateId = 20084002 },
                new CharacterEquipmentEntity { CharacterId = 1, EquipSlot = 8, ItemGuid = 55500008L, ItemTemplateId = 20024002 }
            ];
            session.Skills = StarterLoadoutSeed.StarterSkills
                .Select(s => new CharacterSkillEntity
                {
                    CharacterId = 1,
                    SkillId = s.SkillId,
                    EquippedVariantId = s.EquippedVariantId,
                    Flags = s.Flags
                })
                .ToList();

            // 1. C2S 0x12347D81 (RMB/camera client state notify) must NOT swap weapons
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneClientStateNotifyC2S, new byte[4]), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(session.ActiveWeaponSlot == 0,
                $"0x12347D81 must never swap weapons, got ActiveWeaponSlot={session.ActiveWeaponSlot}");

            // 2. Manual 'Y' swap (0x12344436) swaps to Slot 1, emits 0x1234165C/5B with Slot 8 ItemGuid, and sets ActiveWeaponGlow=1 on active weapon skills
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneWeaponSwapRequestC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> swapFrames = DrainUnpacked(outbound);
            Assert(session.ActiveWeaponSlot == 1, $"0x12344436 must swap to ActiveWeaponSlot=1, got {session.ActiveWeaponSlot}");
            Assert(swapFrames.Any(f => f.Opcode == WorldOpcodes.ZoneWeaponVisualSync1S2C) &&
                   swapFrames.Any(f => f.Opcode == WorldOpcodes.ZoneWeaponVisualSync2S2C),
                "Weapon swap must emit 0x1234165C and 0x1234165B visual sync for active weapon ItemGuid");
            ZoneActiveSkillBarNotify bar = ZoneActiveSkillBarNotify.Parser.ParseFrom(
                swapFrames.First(f => f.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C).Payload.Span);
            Assert(bar.Entries.Any(e => e.ActiveWeaponGlow == 1 && e.UnknownField6 == 0),
                "Active main weapon hotbar skills must set ActiveWeaponGlow=1 (#4=1) for UE4 skill bar background glow");
            Assert(bar.Entries.Where(e => e.UnknownField6 == 6).All(e => e.ActiveWeaponGlow == 0),
                "Inactive weapon skills (UnknownField6=6) must not have ActiveWeaponGlow=1");
        });

        await RunTestAsync("66. Retail Waypoint Fast-Travel (0x12347A42..45 -> 7A6D/7A79), RegionView (0x12346F02/03), & Noticeboard (0x1234677A..7D)", async () =>
        {
            var embeddedRepo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            await embeddedRepo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, embeddedRepo);

            var session = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                EntityId = 20000166UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                KeyExchangeCompleted = true,
                CutsceneCompleted = true,
                PostSpawnUnlocked = true,
                HasPlaintextPosition = true,
                X = -469100.0f,
                Y = 547150.0f,
                Z = -39610.0f
            };
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();

            // 1. World Map ('M') Waypoint Fast-Travel Prepare (0x12347A42 -> 0x12347A43)
            byte[] prepareReq = new ZoneWaypointTeleportPrepareResponse { WaypointGuid = 1559151473613891037UL }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneWaypointTeleportPrepareC2S, prepareReq), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> prepFrames = DrainUnpacked(outbound);
            RawPacketFrame prepRespFrame = prepFrames.First(f => f.Opcode == WorldOpcodes.ZoneWaypointTeleportPrepareS2C);
            ZoneWaypointTeleportPrepareResponse prepResp = ZoneWaypointTeleportPrepareResponse.Parser.ParseFrom(prepRespFrame.Payload.Span);
            Assert(prepResp.WaypointGuid == 1559151473613891037UL,
                $"0x12347A43 must echo waypoint GUID, got 0x{prepResp.WaypointGuid:X}");

            // 2. World Map ('M') Waypoint Fast-Travel Execute (0x12347A44 -> 0x12347A45 + 0x12347A6C + 0x12344432)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneWaypointTeleportExecuteC2S, prepareReq), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> execFrames = DrainUnpacked(outbound);
            RawPacketFrame execRespFrame = execFrames.First(f => f.Opcode == WorldOpcodes.ZoneWaypointTeleportExecuteS2C);
            ZoneWaypointTeleportExecuteResponse execResp = ZoneWaypointTeleportExecuteResponse.Parser.ParseFrom(execRespFrame.Payload.Span);
            Assert(execResp.WarpType == 6u && execResp.Destination is not null && execResp.Heading == 47330u,
                $"0x12347A45 must return WarpType=6 and retail heading, got WarpType={execResp.WarpType}, Heading={execResp.Heading}");
            Assert(execFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEscapeWarpNotifyS2C) &&
                   execFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEscapeTeleportTriggerS2C),
                "0x12347A44 execute must emit 0x12347A6C warp notify and 0x12344432 trigger");

            // 3. Warp arrival ack (0x12347A6D -> 0x12347A79 with heading)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEscapeWarpAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> ackFrames = DrainUnpacked(outbound);
            ZoneEscapePositionConfirm posConfirm = ZoneEscapePositionConfirm.Parser.ParseFrom(
                ackFrames.First(f => f.Opcode == WorldOpcodes.ZoneEscapePositionConfirmS2C).Payload.Span);
            Assert(posConfirm.PositionWrapper.Heading == 47330u,
                $"0x12347A79 must include destination heading 47330, got {posConfirm.PositionWrapper.Heading}");

            // 4. RegionView Complete (0x12346F03 -> 0x1234717F + 0x12346FFC)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneRegionViewCompleteC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> rvFrames = DrainUnpacked(outbound);
            Assert(rvFrames.Any(f => f.Opcode == WorldOpcodes.ZonePropInteract4S2C) &&
                   rvFrames.Any(f => f.Opcode == WorldOpcodes.ZoneRegionViewCompleteAckS2C),
                "C2S 0x12346F03 must return 0x1234717F + 0x12346FFC");

            // 5. Solisium Noticeboard Query/Close (0x1234677A -> 0x1234677B, 0x1234677C -> 0x1234677D, 0x12347E52 -> 0x12347E53)
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneNoticeboardQueryC2S, new byte[19]), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> nbFrames = DrainUnpacked(outbound);
            ZoneNoticeboardResponse nbResp = ZoneNoticeboardResponse.Parser.ParseFrom(
                nbFrames.First(f => f.Opcode == WorldOpcodes.ZoneNoticeboardResponseS2C).Payload.Span);
            Assert(nbResp.FilterTag == "None" && !string.IsNullOrEmpty(nbResp.BoardKey),
                $"0x1234677B must return FilterTag='None' and BoardKey, got FilterTag='{nbResp.FilterTag}', BoardKey='{nbResp.BoardKey}'");
            Assert(nbResp.Products.Count == 656,
                $"0x1234677B must list the 656 retail Special Shop products, got {nbResp.Products.Count}");
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Assert(nbResp.Products.Where(p => p.Stock?.Reset?.NextReset is not null).All(p => p.Stock.Reset.NextReset.UnixSeconds > nowUnix),
                "0x1234677B stock reset timers must be rolled forward past the current time");

            // Byte-level parity: rebuilding at the capture instant must reproduce retail 0x1234677B [2370] exactly.
            string nbCapturePath = Path.Combine(FindRepoRoot(), "captures", "noticeboard_1234677B_chatnoticeboard_2370.bin");
            if (File.Exists(nbCapturePath))
            {
                byte[] retail = await File.ReadAllBytesAsync(nbCapturePath);
                byte[] rebuilt = LibertyCore.World.OpenWorld.NoticeboardCatalog.BuildResponse(
                    embeddedRepo.NoticeboardProducts,
                    "c_0127_Pack",
                    DateTimeOffset.FromUnixTimeSeconds(1797371360)).ToByteArray();
                Assert(retail.AsSpan().SequenceEqual(rebuilt),
                    $"Rebuilt 0x1234677B ({rebuilt.Length}B) must match retail chatnoticeboard.pcapng [2370] ({retail.Length}B) byte-for-byte");
            }

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneNoticeboardCloseC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            Assert(DrainUnpacked(outbound).Any(f => f.Opcode == WorldOpcodes.ZoneNoticeboardCloseAckS2C),
                "C2S 0x1234677C must return 0x1234677D close ack");

            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneUiBoardSyncC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
            Assert(DrainUnpacked(outbound).Any(f => f.Opcode == WorldOpcodes.ZoneUiBoardSyncAckS2C),
                "C2S 0x12347E52 must return 0x12347E53 sync ack");
        });

        await RunTestAsync("67. Retail Combat Catalog: Formula Resolution, TLEffectProperty Graph & Abnormal ModifyGroups", async () =>
        {
            var repo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await repo.LoadWorldCatalogAsync(CancellationToken.None);

            // 1. TLFormulaParameterNew resolves cost / cooldown and TLFormulaRangeNew resolves weapon-scaled range.
            Assert(catalog.Skills.TryGetValue(967094537, out SkillTemplateEntity? gaiaCrash) &&
                   gaiaCrash.ManaCost == 180 && gaiaCrash.CooldownMs == 24000 && gaiaCrash.RangeCm == 350 &&
                   gaiaCrash.TimerAMs == 2700 && gaiaCrash.HitTimeMs == 2000 &&
                   gaiaCrash.PrimaryDamageFormula == "SW2_GaiaCrash_DD",
                "GaiaCrash (967094537) must resolve real 180 MP / 24000ms CD / 350cm range / 2700ms timer / SW2_GaiaCrash_DD");

            Assert(catalog.SkillEffects is not null &&
                   catalog.SkillEffects.TryGetValue(967094537, out SkillEffectEntity? gaiaEff) &&
                   MathF.Abs(gaiaEff.DamageMultiplier - 2.55f) < 0.01f &&
                   gaiaEff.PrimaryEffectKey == "WP_SW2_S_GaiaCrash_DD" &&
                   gaiaEff.PrimaryFormulaType == "kAmountFromAttackPower" &&
                   gaiaEff.Effects.Any(e => e.Key == "WP_SW2_S_GaiaCrash_DD" && e.Group == "Direct_Damage" && MathF.Abs(e.Potency - 2.55f) < 0.01f && MathF.Abs(e.FlatAmount - 37f) < 0.01f) &&
                   gaiaEff.Effects.Any(e => e.Key == "WP_SW2_S_GaiaCrash_Pattern1" && e.Group == "Pattern" && MathF.Abs(e.AreaRangeCm - 400f) < 0.01f),
                "GaiaCrash must link TLEffectProperty rows to its 255%+37 SW2_GaiaCrash_DD formula and 400cm Pattern1-4 rows");

            Assert(catalog.SkillEffects!.TryGetValue(947954158, out SkillEffectEntity? basicEff) &&
                   basicEff.PrimaryEffectKey == "WP_SW2_S_BasicAttack_1_DD" &&
                   basicEff.PrimaryFormulaType == "kAmountFromAttackPowerForPrimeAttack" &&
                   MathF.Abs(basicEff.DamageMultiplier - 1.0f) < 0.01f &&
                   catalog.Skills[947954158].RangeCm == 350 && catalog.Skills[947954158].DamageType == "kMelee",
                "Greatsword BasicAttack_1 must resolve SW2_PrimeAttack_DD 100% potency and 350cm melee range");

            Assert(catalog.SkillEffects!.TryGetValue(955968982, out SkillEffectEntity? dashEff) &&
                   catalog.Skills[955968982].CooldownMs == 15000 && catalog.Skills[955968982].ManaCost == 100 &&
                   catalog.Skills[955968982].RangeCm == 903 && MathF.Abs(dashEff.DamageMultiplier - 1.1f) < 0.01f &&
                   dashEff.PrimaryFormulaType == "kAmountFromAttackPowerMultiplyMoveDistance" &&
                   dashEff.Effects.Any(e => e.Key == "WP_SW2_S_DashAttack_Bind" && e.Abnormal == "abn_WP_SW2_DashAttack_Bind"),
                "DashAttack_Hero must resolve 2.58x 350cm=903cm range, 100 MP / 15000ms CD and the Bind effect row");

            Assert(catalog.Skills.TryGetValue(962272451, out SkillTemplateEntity? strongShot) &&
                   strongShot.ManaCost == 60 && strongShot.CooldownMs == 6000 && strongShot.RangeCm == 1600 &&
                   catalog.SkillEffects!.TryGetValue(962272451, out SkillEffectEntity? strongEff) &&
                   strongEff is { PrimaryFormulaKey: "BO_StrongShot_DD_from_Range" } &&
                   MathF.Abs(strongEff.DamageMultiplier - 3.2f) < 0.01f,
                "Longbow StrongShot_Hero must resolve 60 MP / 6000ms CD / 1600cm range and 320% range-scaled formula");

            // 2. All TLAbnormalState_*.json tables merged with ModifyGroup + disable flags.
            Assert(catalog.Abnormals is { Count: >= 10000 }, $"Expected merged abnormal states >=10000, got {catalog.Abnormals?.Count ?? 0}");
            Assert(catalog.AbnormalsByName!.TryGetValue("abn_WP_SW2_Stun", out AbnormalTemplateRecord? stunAbn) &&
                   stunAbn is { ModifyGroup: "kStun", DisablesMove: true, DisablesAttack: true, IsHardCrowdControl: true },
                "abn_WP_SW2_Stun must expose kStun ModifyGroup with move+attack disable flags");
            Assert(catalog.AbnormalsByName.TryGetValue("abn_WP_SW2_DashAttack_Bind", out AbnormalTemplateRecord? bindAbn) &&
                   bindAbn is { ModifyGroup: "kBind", DisablesMove: true, DisablesAttack: false, IsHardCrowdControl: true },
                "abn_WP_SW2_DashAttack_Bind must expose kBind ModifyGroup with move-only disable");
            Assert(catalog.AbnormalsByName.TryGetValue("abn_WP_SW2_StunAttackArmorDebuff", out AbnormalTemplateRecord? armorDebuff) &&
                   armorDebuff is { ModifyGroup: "kWeaken", IsDebuff: true },
                "abn_WP_SW2_StunAttackArmorDebuff must resolve kWeaken debuff template");

            // 3. Runtime registry hydrates real catalog metadata (non-tutorial Greatsword/Staff skills).
            LibertyCore.World.Combat.SkillDefinition? gaiaDef = LibertyCore.World.Combat.SkillDefinitionRegistry.Default.TryGet(1934189074u);
            Assert(gaiaDef is not null && gaiaDef.MpCost == 180 && gaiaDef.CooldownMs == 24000 && gaiaDef.RangeCm == 350,
                $"Hydrated registry must expose GaiaCrash wire 1934189074 with real 180 MP / 24000ms / 350cm, got {gaiaDef?.MpCost}/{gaiaDef?.CooldownMs}/{gaiaDef?.RangeCm}");
            LibertyCore.World.Combat.SkillDefinition? staffBasic = LibertyCore.World.Combat.SkillDefinitionRegistry.Default.TryGet(1896723514u);
            Assert(staffBasic is not null && staffBasic.RangeCm == 1600 && staffBasic.CooldownMs == 1444 && staffBasic.PerHitDamage == 100,
                $"Hydrated registry must expose Staff BasicAttack_1 wire 1896723514 with 1600cm range / 1444ms / 100 potency, got {staffBasic?.RangeCm}/{staffBasic?.CooldownMs}/{staffBasic?.PerHitDamage}");
        });

        await RunTestAsync("68. Catalog-Driven Combat Runtime: Real MP/Cooldown/Timings, Stun/Bind Application & Heal Casts", async () =>
        {
            var repo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await repo.LoadWorldCatalogAsync(CancellationToken.None);
            var session = new WorldSessionState(Guid.NewGuid(), 11000) { MaxMp = 3000, CurrentMp = 3000, CurrentHp = 3000, MaxHp = 5562 };

            // 1. SkillExecutionEngine resolves real cost / cooldown / range / timings / potency from the catalog.
            ResolvedSkillExecution gaia = SkillExecutionEngine.Resolve(session, repo, 1934189074u, 0u, 50, 0, 350, 1000, 0);
            Assert(gaia.CatalogHit && gaia.MpCost == 180 && gaia.CooldownMs == 24000 && gaia.MaxRangeCm == 350 &&
                   gaia.TimerAMs == 2700 && gaia.HitTimeMs == 2000 && MathF.Abs(gaia.DamageMultiplier - 2.55f) < 0.01f,
                $"GaiaCrash Resolve must return 180 MP / 24000ms CD / 350cm / TimerA 2700 / HitTime 2000 / 2.55x, got MP={gaia.MpCost} CD={gaia.CooldownMs} Range={gaia.MaxRangeCm} TimerA={gaia.TimerAMs} HitTime={gaia.HitTimeMs} Mult={gaia.DamageMultiplier}");

            ResolvedSkillExecution staffHit = SkillExecutionEngine.Resolve(session, repo, 1896723514u, 0u, 10, 0, 350, 1000, 0);
            Assert(staffHit.CatalogHit && staffHit.MaxRangeCm == 1600 && staffHit.TimerAMs == 1444 && staffHit.HitTimeMs == 999 &&
                   staffHit.CooldownMs == 1444 && MathF.Abs(staffHit.DamageMultiplier - 1.0f) < 0.01f,
                $"Staff BasicAttack_1 Resolve must return 1600cm / TimerA 1444 / HitTime 999 / CD 1444, got Range={staffHit.MaxRangeCm} TimerA={staffHit.TimerAMs} HitTime={staffHit.HitTimeMs} CD={staffHit.CooldownMs}");

            // 2. Formula potency resolver uses linked TLEffectProperty descriptor (not fallback heuristics).
            SkillPotency gaiaPotency = CombatDamageCalculator.ResolveSkillPotency(
                catalog.Skills[967094537], catalog.SkillEffects![967094537], fallbackPerHitDamage: 116, DamageType.Melee, referenceBaseWeaponDamage: 105f);
            Assert(MathF.Abs(gaiaPotency.PotencyMultiplier - 2.55f) < 0.01f && MathF.Abs(gaiaPotency.FlatSkillDamage - 37f) < 0.01f,
                $"ResolveSkillPotency must use catalog GaiaCrash descriptor (2.55x + 37 flat), got {gaiaPotency.PotencyMultiplier}x + {gaiaPotency.FlatSkillDamage}");

            // 3. Catalog hit effects apply Stun (kStun) / Bind (kBind) but ignore non-CC flag abnormals.
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var stunTarget = new NpcRuntimeState { EntityId = 70001UL, NpcTemplateId = 2020018, MaxHp = 2600, CurrentHp = 2600, IsHostile = true };
            int stunApplied = LibertyCore.World.Combat.SkillEffectProcessor.ApplyCatalogHitEffects(stunTarget, repo, 1911735536u, 0u, now);
            Assert(stunApplied >= 1 && stunTarget.StunnedUntilUtc > now, $"StunAttack_Hero must apply Stun from abn_WP_SW2_Stun (applied={stunApplied})");

            var bindTarget = new NpcRuntimeState { EntityId = 70002UL, NpcTemplateId = 2020018, MaxHp = 2600, CurrentHp = 2600, IsHostile = true };
            int bindApplied = LibertyCore.World.Combat.SkillEffectProcessor.ApplyCatalogHitEffects(bindTarget, repo, 1911937964u, 0u, now);
            Assert(bindApplied >= 1 && bindTarget.BoundUntilUtc > now && bindTarget.StunnedUntilUtc == DateTimeOffset.MinValue,
                $"DashAttack_Hero must apply Bind (kBind) without Stun (applied={bindApplied})");

            var flagTarget = new NpcRuntimeState { EntityId = 70003UL, NpcTemplateId = 2020018, MaxHp = 2600, CurrentHp = 2600, IsHostile = true };
            LibertyCore.World.Combat.SkillEffectProcessor.ApplyCatalogHitEffects(flagTarget, repo, 1912351328u, 0u, now);
            Assert(flagTarget.StunnedUntilUtc == DateTimeOffset.MinValue && flagTarget.BoundUntilUtc == DateTimeOffset.MinValue,
                "MainAttack_Hero non-CC flag abnormal must not stun or bind the target");

            // 4. Catalog self-cast heal applies Instant_Heal descriptor amount.
            var healSession = new WorldSessionState(Guid.NewGuid(), 11000) { CurrentHp = 3000, MaxHp = 5562 };
            int healed = LibertyCore.World.Combat.SkillEffectProcessor.ApplyCatalogCastEffects(healSession, repo, 1886292806u, 0u, now);
            Assert(healed >= 1 && healSession.CurrentHp == 4200, $"Potion Normal_03 must heal 1200 HP (3000 -> 4200), got {healSession.CurrentHp} (applied={healed})");
        });

        await RunTestAsync("69. Catalog Skill Hash Aliases, Weapon Affinity, Real Staff Variants & Safe Dash/Encrypted Move Anchoring", async () =>
        {
            var repo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await repo.LoadWorldCatalogAsync(CancellationToken.None);
            Assert(catalog.SkillHashAliases is { Count: > 0 }, "Catalog must expose SkillHashAliases");
            Assert(catalog.SkillHashAliases!.TryGetValue(1896555636u, out int staffWideId) && staffWideId == 968087134,
                $"SkillSet base hash 1896555636 must alias to TLSkill 968087134, got {staffWideId}");
            Assert(catalog.SkillHashAliases.TryGetValue(1936174268u, out int staffWideVariantId) && staffWideVariantId == 968087134,
                "Variant wire hash 1936174268 must alias to TLSkill 968087134");

            Assert(LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, 1896555636u) == 1936174268u,
                "Staff kButton01 base 1896555636 must resolve to cast variant 1936174268");
            Assert(LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, 1895887488u) == 1896723514u,
                "Staff prime 1895887488 must resolve to variant 1896723514");
            Assert(LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, 1924210320u) == 1926018332u,
                "Staff defense 1924210320 must resolve to variant 1926018332");
            Assert(LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, 1897769536u) == 1912351328u,
                "Retail-verified GS Valiant Brawl 1897769536 must keep resolving to 1912351328");

            var session = new WorldSessionState(Guid.NewGuid(), 11000) { MaxMp = 8400, CurrentMp = 8400, CurrentHp = 16362, MaxHp = 16362 };
            ResolvedSkillExecution staffWide = SkillExecutionEngine.Resolve(session, repo, 1896555636u, 0u, 70, 0, 1600, 12000, 0);
            Assert(staffWide.CatalogHit && staffWide.MpCost == 70 && staffWide.CooldownMs == 12000 && staffWide.MaxRangeCm == 1600 &&
                   staffWide.TimerAMs == 2700 && staffWide.HitTimeMs == 2160 && MathF.Abs(staffWide.DamageMultiplier - 1.5f) < 0.01f,
                $"Staff WideAreaAttack base hash must resolve catalog data (70 MP/12000ms/1600cm/TimerA 2700/1.5x), got Hit={staffWide.CatalogHit} MP={staffWide.MpCost} CD={staffWide.CooldownMs} Range={staffWide.MaxRangeCm} TimerA={staffWide.TimerAMs} HitTime={staffWide.HitTimeMs} Mult={staffWide.DamageMultiplier}");
            ResolvedSkillExecution staffWideVariant = SkillExecutionEngine.Resolve(session, repo, 1936174268u, 1896555636u, 70, 0, 1600, 12000, 0);
            Assert(staffWideVariant.CatalogHit && staffWideVariant.MpCost == 70 && staffWideVariant.TimerAMs == 2700 && MathF.Abs(staffWideVariant.DamageMultiplier - 1.5f) < 0.01f,
                "Staff WideAreaAttack variant hash must resolve identical catalog data");

            Assert(LibertyCore.World.Combat.SkillCatalogResolver.IsSkillAllowedForWeapon(catalog, 1936174268u, 1896555636u, "Staff"),
                "Staff skill must be allowed with Staff equipped");
            Assert(!LibertyCore.World.Combat.SkillCatalogResolver.IsSkillAllowedForWeapon(catalog, 1936174268u, 1896555636u, "Greatsword"),
                "Staff skill must be rejected while Greatsword is active");
            Assert(!LibertyCore.World.Combat.SkillCatalogResolver.IsSkillAllowedForWeapon(catalog, 1912351328u, 1897769536u, "Staff"),
                "Greatsword skill must be rejected while Staff is active");
            Assert(LibertyCore.World.Combat.SkillCatalogResolver.IsSkillAllowedForWeapon(catalog, 1912351328u, 1897769536u, "Greatsword"),
                "Greatsword skill must be allowed with Greatsword equipped");

            ResolvedSkillExecution powerShot = SkillExecutionEngine.Resolve(session, repo, 1929163952u, 1894071908u, 100, 0, 1600, 18000, 1);
            Assert(!powerShot.IsDash && powerShot.DashDistanceCm == 0,
                $"PowerShot_Charge must not be a dash, got IsDash={powerShot.IsDash} DashDistance={powerShot.DashDistanceCm}");

            var moveSession = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                PostSpawnUnlocked = true,
                KeyExchangeCompleted = true,
                EntityId = 20000099UL,
                X = 1000f, Y = 2000f, Z = 3000f,
                AnchorX = 1000f, AnchorY = 2000f, AnchorZ = 3000f,
                HasPlaintextPosition = true
            };
            var charRepo2 = new InMemoryCharacterRepository();
            var router2 = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo2, new WorldCommandChannel(), repo);
            var out2 = Channel.CreateUnbounded<RawPacketFrame>();
            await router2.HandleFrameAsync(moveSession, new RawPacketFrame(WorldOpcodes.ZoneMoveSyncC2S, new byte[] { 0xFF, 0xFF, 0xFF }), out2.Writer, CancellationToken.None);
            Assert(!moveSession.HasPlaintextPosition &&
                   MathF.Abs(moveSession.X - moveSession.AnchorX) < 0.01f &&
                   MathF.Abs(moveSession.Y - moveSession.AnchorY) < 0.01f &&
                   MathF.Abs(moveSession.Z - moveSession.AnchorZ) < 0.01f,
                "Encrypted MoveSync must clear HasPlaintextPosition and sync X/Y/Z with the tracked Anchor");
            await router2.HandleFrameAsync(moveSession, new RawPacketFrame(WorldOpcodes.ZoneEntityStopC2S, new byte[] { 0xFF, 0xFF, 0xFF }), out2.Writer, CancellationToken.None);
            Assert(!moveSession.HasPlaintextPosition && MathF.Abs(moveSession.X - moveSession.AnchorX) < 0.01f,
                "Encrypted EntityStop must keep X/Y/Z synced to Anchor");

            var dashSession = new WorldSessionState(Guid.NewGuid(), 11000)
            {
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                EntityId = 20000098UL,
                X = WorldPacketRouter.KastletonTownHubCenter.X,
                Y = WorldPacketRouter.KastletonTownHubCenter.Y,
                Z = WorldPacketRouter.KastletonTownHubCenter.Z,
                AnchorX = WorldPacketRouter.KastletonTownHubCenter.X,
                AnchorY = WorldPacketRouter.KastletonTownHubCenter.Y,
                AnchorZ = WorldPacketRouter.KastletonTownHubCenter.Z,
                HasPlaintextPosition = false
            };
            var dashTarget = new NpcRuntimeState
            {
                EntityId = 990002UL, NpcTemplateId = 1000022, IsHostile = true, MaxHp = 100, CurrentHp = 100,
                X = dashSession.X + 900f, Y = dashSession.Y, Z = dashSession.Z
            };
            var dashSpec = new ResolvedSkillExecution(0, 0, 0, 1500, 15000, 1, "dash", "single_enemy", 1.1f, 1050, 180, 675);
            FloorElevationGrid floorGrid = FloorElevationGrid.LoadFromCatalogOrDisk(repo);
            float dashExpectedX = dashSession.X + 720f;
            float dashStartX = dashSession.X;
            (float ddx, float ddy, float ddz, ZoneDashMotion dmotion) = SkillExecutionEngine.ApplyDashMovement(
                dashSession, dashSpec, dashSession.X, dashSession.Y, dashSession.Z, 0u, dashTarget, (_, _, _, fz) => fz, DateTimeOffset.UtcNow, floorGrid);
            Assert(dmotion is not null &&
                   MathF.Abs(ddx - dashExpectedX) < 0.01f && MathF.Abs(ddy - dashSession.Y) < 0.01f && MathF.Abs(ddz - dashSession.Z) < 0.01f &&
                   MathF.Abs(dmotion.Destination.Position.X - dashExpectedX) < 0.01f,
                $"Uncovered-navmesh encrypted dash must move to the capped standoff (720cm, no warp) with DashMotion, got motion={dmotion is not null} movedX={ddx - dashStartX:F1}cm");
        });

        await RunTestAsync("70. C2S-Driven Combat: Staff 3-Hit LMB Chain, 400ms GCD, EffectId=2*Uid, Cast Position #7, Dash Aim #8 & Uncovered Dash", async () =>
        {
            var repo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await repo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, repo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var sim = new WorldSimulationEngine(
                NullLogger<WorldSimulationEngine>.Instance,
                worldOptions,
                cmdChannel,
                new AoiGrid(worldOptions),
                new WorldSessionRegistry(),
                repo);
            var session = new WorldSessionState(Guid.NewGuid(), 11057)
            {
                EntityId = 20000057UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                X = -460000f, Y = 513000f, Z = -48148f,
                AnchorX = -460000f, AnchorY = 513000f, AnchorZ = -48148f,
                HasPlaintextPosition = false,
                ActiveWeaponSlot = 0,
                MaxHp = 5562, CurrentHp = 5562, MaxMp = 3000, CurrentMp = 3000, MaxStamina = 3000, CurrentStamina = 3000
            };
            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            ItemTemplateEntity gsItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Greatsword", StringComparison.OrdinalIgnoreCase));
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, repo, 0, staffItem.ItemId);
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, repo, 1, gsItem.ItemId);
            NpcRuntimeState wolf = (await router.SpawnCatalogNpcAsync(session, 1000022, session.X + 800.0f, session.Y, session.Z, hostileOverride: true, outbound.Writer, CancellationToken.None))!;
            session.CurrentTargetEntityId = wolf.EntityId;
            DrainUnpacked(outbound);

            // 1. Catalog EffectId = 2 * primary Direct_Damage TLEffectProperty uid (verified handler 0x12344A7F rule).
            Assert(LibertyCore.World.Combat.SkillDefinitionRegistry.Default.TryGet(1926583472u) is { EffectId: 1897779950u },
                "Staff MainAttack_Hero (0x72D554B0) must carry EffectId 1897779950 (2*uid 948889975)");
            Assert(LibertyCore.World.Combat.SkillDefinitionRegistry.Default.TryGet(1897384560u) is { EffectId: 1897253488u },
                "Staff BasicAttack_2 must carry EffectId 1897253488 (2*uid 948626744)");
            Assert(LibertyCore.World.Combat.SkillDefinitionRegistry.Default.TryGet(1925535758u) is { EffectId: 1897951784u },
                "Staff WideAreaDebuffAttack_Hero must carry EffectId 1897951784 (primary Area_DD 2*uid 948975892)");
            Assert(LibertyCore.World.Combat.SkillDefinitionRegistry.Default.TryGet(1936174268u) is { EffectId: 1934178594u },
                "Staff WideAreaAttack_Hero_1 (no own descriptors) must borrow ancestor descriptors: EffectId 1934178594 = 2*uid 967089297 (DD_Hero)");
            LibertyCore.World.Combat.SkillDefinition? staffBasic1 = LibertyCore.World.Combat.SkillDefinitionRegistry.Default.TryGet(1896723514u);
            Assert(staffBasic1 is { RangeCm: 1600 } && MathF.Abs(staffBasic1.Area.ProjectileSpeedCmPerSec - 3000f) < 0.01f,
                $"Staff BasicAttack_1 must hydrate 1600cm range and 3000cm/s projectile speed, got range={staffBasic1?.RangeCm} speed={staffBasic1?.Area.ProjectileSpeedCmPerSec}");

            // 2. Staff kPrimeSkill trigger rotates the real 3-hit chain BasicAttack_1 -> 2 -> 3 -> 1 with catalog timings.
            uint[] chain = [1896723514u, 1897384560u, 1897646740u, 1896723514u];
            uint[] nextChain = [1897384560u, 1897646740u, 1896723514u, 1897384560u];
            int[] chainTimers = [1444, 945, 1660, 1444];
            for (int i = 0; i < chain.Length; i++)
            {
                session.PendingPlayerHits.Clear();
                session.ActionLockUntilUtc = DateTimeOffset.MinValue;
                session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
                session.LastSkillCastUtc = DateTimeOffset.MinValue;
                await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneSkillTriggerC2S, TriggerPayload(1895887488u)), outbound.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> frames = DrainUnpacked(outbound);
                ZoneEntityCombatStateNotify castState = ZoneEntityCombatStateNotify.Parser.ParseFrom(
                    frames.First(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C).Payload.Span);
                Assert(castState.StateHash == chain[i] && castState.TimerA == chainTimers[i],
                    $"Staff LMB trigger #{i + 1} must cast 0x{chain[i]:X8} TimerA={chainTimers[i]}, got 0x{castState.StateHash:X8} TimerA={castState.TimerA}");
                ZoneActiveSkillBarNotify bar = ZoneActiveSkillBarNotify.Parser.ParseFrom(
                    frames.First(f => f.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C).Payload.Span);
                Assert(bar.Entries.Any(e => e.SkillId == 1895887488u && e.EquippedVariantOrFlag == nextChain[i]),
                    $"Staff LMB trigger #{i + 1} must announce next chain variant 0x{nextChain[i]:X8} in 0x12346878");
            }

            // 3. C2S cast #7 position replaces a stale encrypted-movement anchor; #9 target + #3 variant drive the cast.
            float castPosX = session.X + 200.0f;
            float castPosY = session.Y;
            float castPosZ = session.Z;
            session.PendingPlayerHits.Clear();
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;
            session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
            session.LastSkillCastUtc = DateTimeOffset.MinValue;
            session.AnchorX = -470000f;
            session.AnchorY = castPosY;
            session.AnchorZ = castPosZ;
            session.X = session.AnchorX;
            session.Y = session.AnchorY;
            session.Z = session.AnchorZ;
            session.CurrentMp = 3000;
            byte[] mainCast = new ZoneActionOrSkillCastRequest
            {
                BaseSkillHash = 1895900240u,
                SkillHash = 1926583472u,
                Position = new WorldVector3 { X = castPosX, Y = castPosY, Z = castPosZ },
                TargetPosition = new WorldVector3 { X = wolf.X, Y = wolf.Y, Z = wolf.Z },
                TargetEntityId = wolf.EntityId
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, mainCast), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> mainFrames = DrainUnpacked(outbound);
            Assert(MathF.Abs(session.X - castPosX) < 0.01f && MathF.Abs(session.AnchorX - castPosX) < 0.01f,
                $"C2S cast #7 must sync server/anchor X from stale -470000 to {castPosX:F1}, got X={session.X:F1} AnchorX={session.AnchorX:F1}");
            Assert(mainFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C &&
                   ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash == 1926583472u),
                "Staff MainAttack_Hero cast from synced #7 position (600cm from wolf) must execute with StateHash=1926583472");
            InvokeStepPendingPlayerHits(sim, session, outbound.Writer, DateTimeOffset.UtcNow.AddSeconds(5));
            IReadOnlyList<RawPacketFrame> hitFrames = DrainUnpacked(outbound);
            ZoneSkillHitEffectNotify? mainHit = hitFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneSkillHitEffectNotifyS2C)
                .Select(f => ZoneSkillHitEffectNotify.Parser.ParseFrom(f.Payload.Span))
                .FirstOrDefault(h => h.SkillHash == 1926583472u);
            Assert(mainHit is not null && mainHit.EffectId == 1897779950u,
                $"Staff MainAttack_Hero hit must send wire EffectId 1897779950, got {mainHit?.EffectId}");

            // 4. Catalog global cooldown is 400ms and accepts the 200ms CheckToleranceMs window.
            ResolvedSkillExecution mainSpec = SkillExecutionEngine.Resolve(session, repo, 1926583472u, 1895900240u, 80, 0, 1600, 6000, 0);
            Assert(mainSpec.GlobalCooldownMs == 400,
                $"Catalog skills must use the real 400ms GCD (no 700ms floor), got {mainSpec.GlobalCooldownMs}");
            DateTimeOffset gcdNow = DateTimeOffset.UtcNow;
            session.GlobalCooldownUntilUtc = gcdNow.AddMilliseconds(120);
            Assert(LibertyCore.World.Combat.SkillCooldownTracker.IsGlobalCooldownReady(session, gcdNow, out _),
                "400ms GCD with 120ms remaining must be ready inside the 200ms tolerance");
            session.GlobalCooldownUntilUtc = gcdNow.AddMilliseconds(260);
            Assert(!LibertyCore.World.Combat.SkillCooldownTracker.IsGlobalCooldownReady(session, gcdNow, out _),
                "400ms GCD with 260ms remaining must still reject");
            session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;

            // 5. Precision Dash in the unmapped live area uses C2S #7 position and #8 dash destination (capped, with DashMotion).
            session.ActiveWeaponSlot = 1;
            session.PendingPlayerHits.Clear();
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;
            session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
            session.LastSkillCastUtc = DateTimeOffset.MinValue;
            session.CurrentStamina = 3000;
            float dashPosX = session.X;
            float dashPosY = session.Y;
            float dashPosZ = session.Z;
            float dashAimX = dashPosX + 700.0f;
            byte[] dashCast = new ZoneActionOrSkillCastRequest
            {
                BaseSkillHash = 1898294348u,
                SkillHash = 1911937964u,
                Position = new WorldVector3 { X = dashPosX, Y = dashPosY, Z = dashPosZ },
                TargetPosition = new WorldVector3 { X = dashAimX, Y = dashPosY, Z = dashPosZ },
                TargetEntityId = wolf.EntityId
            }.ToByteArray();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, dashCast), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> dashFrames = DrainUnpacked(outbound);
            ZoneEntityCombatStateNotify? dashNotify = dashFrames
                .Where(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C)
                .Select(f => ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span))
                .FirstOrDefault(c => c.StateHash == 1911937964u);
            float dashMovedX = session.X - dashPosX;
            Assert(dashNotify?.DashMotion is not null &&
                   MathF.Abs(dashMovedX - 700.0f) < 1.0f &&
                   MathF.Abs(dashNotify.DashMotion.Destination.Position.X - dashAimX) < 1.0f,
                $"Precision Dash must follow C2S #8 destination +700cm and emit DashMotion, got motion={dashNotify?.DashMotion is not null} movedX={dashMovedX:F1}");
        });

        await RunTestAsync("71. Active Hotbar Skills (Staff & Greatsword 1-4) Cast From C2S Variants With Catalog Data, GS Cleave & Stun", async () =>
        {
            var repo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await repo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, repo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var sim = new WorldSimulationEngine(
                NullLogger<WorldSimulationEngine>.Instance,
                worldOptions,
                cmdChannel,
                new AoiGrid(worldOptions),
                new WorldSessionRegistry(),
                repo);
            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(
                NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, repo);
            var session = new WorldSessionState(Guid.NewGuid(), 11058)
            {
                EntityId = 20000058UL,
                ZoneId = WorldPacketRouter.OpenWorldZoneId,
                CutsceneCompleted = true,
                X = -460000f, Y = 513000f, Z = -48148f,
                AnchorX = -460000f, AnchorY = 513000f, AnchorZ = -48148f,
                HasPlaintextPosition = false,
                ActiveWeaponSlot = 0,
                MaxHp = 5562, CurrentHp = 5562, MaxMp = 3000, CurrentMp = 3000, MaxStamina = 3000, CurrentStamina = 3000
            };
            ItemTemplateEntity staffItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Staff", StringComparison.OrdinalIgnoreCase));
            ItemTemplateEntity gsItem = catalog.Items.Values.First(i => i.WeaponType.Equals("Greatsword", StringComparison.OrdinalIgnoreCase));
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, repo, 0, staffItem.ItemId);
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, repo, 1, gsItem.ItemId);
            NpcRuntimeState wolfA = (await router.SpawnCatalogNpcAsync(session, 1000022, session.X + 250.0f, session.Y, session.Z, hostileOverride: true, outbound.Writer, CancellationToken.None))!;
            NpcRuntimeState wolfB = (await router.SpawnCatalogNpcAsync(session, 1000022, session.X + 250.0f, session.Y + 90.0f, session.Z, hostileOverride: true, outbound.Writer, CancellationToken.None))!;
            NpcRuntimeState wolfC = (await router.SpawnCatalogNpcAsync(session, 1000022, session.X - 450.0f, session.Y, session.Z, hostileOverride: true, outbound.Writer, CancellationToken.None))!;
            DrainUnpacked(outbound);

            byte[] MakeCast(uint baseHash, uint variant, float ax, float ay, float az, ulong targetId) =>
                new ZoneActionOrSkillCastRequest
                {
                    BaseSkillHash = baseHash,
                    SkillHash = variant,
                    Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
                    TargetPosition = new WorldVector3 { X = ax, Y = ay, Z = az },
                    TargetEntityId = targetId
                }.ToByteArray();
            void ResetCastState(NpcRuntimeState target)
            {
                session.PendingPlayerHits.Clear();
                session.ActionLockUntilUtc = DateTimeOffset.MinValue;
                session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
                session.LastSkillCastUtc = DateTimeOffset.MinValue;
                session.AutoAttackBlockedUntilUtc = DateTimeOffset.MinValue;
                session.CurrentMp = 3000;
                session.CurrentStamina = 3000;
                session.CurrentTargetEntityId = target.EntityId;
                target.CurrentHp = target.MaxHp;
                target.StunnedUntilUtc = DateTimeOffset.MinValue;
                target.BoundUntilUtc = DateTimeOffset.MinValue;
            }

            // 1. Staff hotbar 1-4: each C2S variant casts with catalog TimerA, MP cost, cooldown feature and hit EffectId.
            (uint staffPrimeBase, List<uint> staffButtons, _) = equipHandler.ResolveWeaponHotbarFromCatalog("Staff");
            uint[] staffVariants = [1936174268u, 1925535758u, 1936858852u, 1926583472u];
            int[] staffMp = [70, 200, 200, 80];
            int[] staffTimerA = [2700, 2025, 972, 1350];
            uint[] staffEffectIds = [1934178594u, 1897951784u, 1937010068u, 1897779950u];
            Assert(staffButtons.Count == 4, $"Staff hotbar must have 4 active skills, got {staffButtons.Count}");
            for (int i = 0; i < 4; i++)
            {
                uint variant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, staffButtons[i]);
                Assert(variant == staffVariants[i], $"Staff hotbar {i + 1} base 0x{staffButtons[i]:X8} must resolve to variant 0x{staffVariants[i]:X8}, got 0x{variant:X8}");
                ResetCastState(wolfA);
                await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                    MakeCast(staffButtons[i], variant, wolfA.X, wolfA.Y, wolfA.Z, wolfA.EntityId)), outbound.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> frames = DrainUnpacked(outbound);
                ZoneEntityCombatStateNotify? castState = frames.Where(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C)
                    .Select(f => ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span)).FirstOrDefault(c => c.StateHash == variant);
                PendingPlayerSkillImpact? impact = session.PendingPlayerHits.FirstOrDefault(h => h.TargetEntityId == wolfA.EntityId);
                Assert(castState is not null && castState.TimerA == staffTimerA[i],
                    $"Staff hotbar {i + 1} must cast variant 0x{variant:X8} TimerA={staffTimerA[i]}, got TimerA={castState?.TimerA}");
                Assert(3000 - session.CurrentMp == staffMp[i], $"Staff hotbar {i + 1} must cost {staffMp[i]} MP from catalog, spent {3000 - session.CurrentMp}");
                Assert(impact is not null && impact.EffectId == staffEffectIds[i], $"Staff hotbar {i + 1} hit must use EffectId {staffEffectIds[i]}, got {impact?.EffectId}");
            }

            // Re-casting Staff MainAttack_Hero at once rejects on cooldown with no MP/sequence change and a clean cast-end.
            ResetCastState(wolfA);
            int mainSeqBefore = session.CastSequence;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                MakeCast(staffButtons[3], staffVariants[3], wolfA.X, wolfA.Y, wolfA.Z, wolfA.EntityId)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> cdFrames = DrainUnpacked(outbound);
            Assert(!cdFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C && ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash == staffVariants[3]) &&
                   session.CastSequence == mainSeqBefore && session.CurrentMp == 3000 &&
                   cdFrames.Any(f => f.Opcode == WorldOpcodes.ZoneSkillCastEndNotifyS2C),
                "Repeated Staff MainAttack_Hero click must reject on cooldown with no MP/sequence change and a clean cast-end");

            // 1b. Client auto-attack triggers (0x12344457) during a Staff hotbar cast must be ignored: the skill must
            // not be hijacked by a basic attack mid-cast. Once the cast window ends the trigger casts the basic again.
            ResetCastState(wolfA);
            session.NoCooldown = true;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                MakeCast(staffButtons[0], staffVariants[0], wolfA.X, wolfA.Y, wolfA.Z, wolfA.EntityId)), outbound.Writer, CancellationToken.None);
            DrainUnpacked(outbound);
            Assert(session.AutoAttackBlockedUntilUtc > DateTimeOffset.UtcNow.AddMilliseconds(1500),
                $"Staff kButton01 cast must block auto-attack triggers for its 2700ms cast window, blockedUntil={session.AutoAttackBlockedUntilUtc:O}");
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneSkillTriggerC2S, TriggerPayload(staffPrimeBase)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> midCastTriggerFrames = DrainUnpacked(outbound);
            Assert(!midCastTriggerFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C &&
                   ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash != staffVariants[0]) &&
                   session.PendingPlayerHits.All(h => h.SkillHash == staffVariants[0]),
                "Auto-attack trigger during a Staff hotbar cast must be ignored and never replace the skill with a basic attack");
            uint staffBasicVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, staffPrimeBase);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                CastPayload(staffPrimeBase, staffBasicVariant, wolfA.EntityId)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> midCastBasicFrames = DrainUnpacked(outbound);
            Assert(!midCastBasicFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C) &&
                   session.PendingPlayerHits.All(h => h.SkillHash == staffVariants[0]),
                "57B basic-attack cast (0x12344473) arriving during a Staff hotbar cast must be ignored, not replace the skill");
            session.AutoAttackBlockedUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(-1);
            session.ActionLockUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(-500);
            session.LastSkillCastUtc = DateTimeOffset.UtcNow.AddSeconds(-2);
            session.PendingPlayerHits.Clear();
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneSkillTriggerC2S, TriggerPayload(staffPrimeBase)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> postCastTriggerFrames = DrainUnpacked(outbound);
            Assert(postCastTriggerFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C) &&
                   session.PendingPlayerHits.Count > 0 && session.PendingPlayerHits.All(h => h.SkillHash != staffVariants[0]),
                "Auto-attack trigger after the hotbar cast window must cast a basic attack again");
            session.NoCooldown = false;

            // 2. Greatsword Slash I cleaves both wolves in the 300cm/160deg cone, not the wolf behind.
            session.ActiveWeaponSlot = 1;
            session.AutoAttackComboStep = 0;
            ResetCastState(wolfA);
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneSkillTriggerC2S, TriggerPayload(1897506892u)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> cleaveFrames = DrainUnpacked(outbound);
            Assert(cleaveFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C &&
                   ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash == 1895908316u),
                "Greatsword LMB trigger must cast Slash I (1895908316)");
            List<ulong> cleaveTargets = session.PendingPlayerHits.Select(h => h.TargetEntityId).Distinct().OrderBy(id => id).ToList();
            Assert(cleaveTargets.Count == 2 && cleaveTargets.Contains(wolfA.EntityId) && cleaveTargets.Contains(wolfB.EntityId) && !cleaveTargets.Contains(wolfC.EntityId),
                $"Greatsword Slash I must cleave wolves A+B (300cm/160deg cone) and skip wolf C behind, got [{string.Join(",", cleaveTargets)}]");

            // 2b. A hotbar skill pressed immediately after an auto-attack swing must cancel that swing, not be rejected
            // into auto attack by the animation lock.
            (_, List<uint> quickGsButtons, _) = equipHandler.ResolveWeaponHotbarFromCatalog("Greatsword");
            uint quickValiantVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, quickGsButtons[0]);
            session.NoCooldown = true;
            await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                MakeCast(quickGsButtons[0], quickValiantVariant, wolfA.X, wolfA.Y, wolfA.Z, wolfA.EntityId)), outbound.Writer, CancellationToken.None);
            IReadOnlyList<RawPacketFrame> quickCancelFrames = DrainUnpacked(outbound);
            Assert(quickCancelFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C &&
                   ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash == quickValiantVariant),
                "Hotbar skill pressed right after an auto-attack swing must cast the skill (cancel the swing), not be rejected into auto attack");
            session.NoCooldown = false;

            // 3. Greatsword hotbar 1-4: Valiant Brawl (3 hits + cleave), Precision Dash (#8 aim), Stun (stuns on hit), Counter Attack.
            (_, List<uint> gsButtons, _) = equipHandler.ResolveWeaponHotbarFromCatalog("Greatsword");
            uint[] gsVariants = [1912351328u, 1911937964u, 1911735536u, 1934119240u];
            int[] gsMp = [70, 100, 150, 120];
            int[] gsTimerA = [675, 675, 1350, 2025];
            uint[] gsEffectIds = [1910778464u, 1882443436u, 1897039624u, 1881267626u];
            Assert(gsButtons.Count == 4, $"Greatsword hotbar must have 4 active skills, got {gsButtons.Count}");
            for (int i = 0; i < 4; i++)
            {
                uint variant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, gsButtons[i]);
                Assert(variant == gsVariants[i], $"Greatsword hotbar {i + 1} base 0x{gsButtons[i]:X8} must resolve to variant 0x{gsVariants[i]:X8}, got 0x{variant:X8}");
                ResetCastState(wolfA);
                float aimX = i == 1 ? session.X + 200.0f : wolfA.X;
                float aimY = i == 1 ? session.Y : wolfA.Y;
                await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                    MakeCast(gsButtons[i], variant, aimX, aimY, session.Z, wolfA.EntityId)), outbound.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> frames = DrainUnpacked(outbound);
                ZoneEntityCombatStateNotify? castState = frames.Where(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C)
                    .Select(f => ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span)).FirstOrDefault(c => c.StateHash == variant);
                PendingPlayerSkillImpact? impact = session.PendingPlayerHits.FirstOrDefault(h => h.TargetEntityId == wolfA.EntityId);
                Assert(castState is not null && castState.TimerA == gsTimerA[i],
                    $"Greatsword hotbar {i + 1} must cast variant 0x{variant:X8} TimerA={gsTimerA[i]}, got TimerA={castState?.TimerA}");
                Assert(3000 - session.CurrentMp == gsMp[i], $"Greatsword hotbar {i + 1} must cost {gsMp[i]} MP from catalog, spent {3000 - session.CurrentMp}");
                Assert(impact is not null && impact.EffectId == gsEffectIds[i], $"Greatsword hotbar {i + 1} hit must use EffectId {gsEffectIds[i]}, got {impact?.EffectId}");
                if (i == 0)
                {
                    Assert(session.PendingPlayerHits.Count(h => h.TargetEntityId == wolfA.EntityId) == 3,
                        "Valiant Brawl must queue 3 hits on the primary target");
                    Assert(session.PendingPlayerHits.Any(h => h.TargetEntityId == wolfB.EntityId) && !session.PendingPlayerHits.Any(h => h.TargetEntityId == wolfC.EntityId),
                        "Valiant Brawl must cleave wolf B (250cm/180deg) and skip wolf C behind");
                }
                else if (i == 1)
                {
                    Assert(castState!.DashMotion is not null && MathF.Abs(session.X - aimX) < 1.0f,
                        $"Precision Dash must move to the C2S #8 destination {aimX:F1}, got X={session.X:F1}");
                }
                else if (i == 2)
                {
                    InvokeStepPendingPlayerHits(sim, session, outbound.Writer, DateTimeOffset.UtcNow.AddSeconds(5));
                    DrainUnpacked(outbound);
                    Assert(wolfA.StunnedUntilUtc > DateTimeOffset.UtcNow,
                        "StunAttack_Hero hit must stun the target (StunnedUntilUtc in the future)");
                }
            }
        });

        await RunTestAsync("72. All 10 Weapons: Hotbar 1-4, LMB Chains, Q Defense & Friendly Self-Casts From C2S", async () =>
        {
            var repo = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader(devDataOverrideDir: null, isDevelopment: false);
            WorldTemplateCatalog catalog = await repo.LoadWorldCatalogAsync(CancellationToken.None);
            var charRepo = new InMemoryCharacterRepository();
            var cmdChannel = new WorldCommandChannel();
            var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, repo);
            var outbound = Channel.CreateUnbounded<RawPacketFrame>();
            IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
            var sim = new WorldSimulationEngine(
                NullLogger<WorldSimulationEngine>.Instance,
                worldOptions,
                cmdChannel,
                new AoiGrid(worldOptions),
                new WorldSessionRegistry(),
                repo);
            var equipHandler = new LibertyCore.World.Handlers.EquipmentAndWeaponHandler(
                NullLogger<LibertyCore.World.Handlers.EquipmentAndWeaponHandler>.Instance, repo);

            // Canonical weapon slot matching must never confuse Sword with Greatsword or Bow with Crossbow.
            Assert(LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType("Sword", "Sword", "Greatsword", 0) == 0 &&
                   LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType("Sword", "Greatsword", "Sword", 0) == 1 &&
                   LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType("Greatsword", "Sword", "Greatsword", 0) == 1 &&
                   LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType("Greatsword", "Greatsword", "Sword", 0) == 0 &&
                   LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType("Crossbow", "Longbow", "Crossbow", 0) == 1 &&
                   LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType("Longbow", "Crossbow", "Longbow", 0) == 1,
                "ResolveWeaponSlotForType must match canonical weapon names exactly (Sword != Greatsword, Bow != Crossbow)");

            (string Weapon, uint FirstStage, uint SecondStage, int SelfCastButton)[] weapons =
            [
                ("Greatsword", 1895908316u, 1896825994u, -1),
                ("Longbow", 1895103854u, 1895046634u, -1),
                ("Crossbow", 1895162480u, 1895051124u, 1),
                ("Dagger", 1894231266u, 1895628270u, 2),
                ("Gauntlet", 1881160830u, 1881159204u, -1),
                ("Orb", 1928713558u, 1928582504u, 3),
                ("Spear", 1928596548u, 1927549424u, -1),
                ("Staff", 1896723514u, 1897384560u, -1),
                ("Sword", 1895879456u, 1896536758u, -1),
                ("Wand", 1903850782u, 1901229826u, 2)
            ];

            HashSet<string> catalogSkillKeys = catalog.Skills.Values
                .Where(s => !string.IsNullOrWhiteSpace(s.NameKey))
                .SelectMany(s => LibertyCore.World.Combat.SkillCatalogResolver.EnumerateSkillKeyCandidates(s.NameKey))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            for (int wi = 0; wi < weapons.Length; wi++)
            {
                (string weapon, uint firstStage, uint secondStage, int selfCastButton) = weapons[wi];
                var session = new WorldSessionState(Guid.NewGuid(), 11059 + wi)
                {
                    EntityId = 20000059UL + (ulong)wi,
                    ZoneId = WorldPacketRouter.OpenWorldZoneId,
                    CutsceneCompleted = true,
                    X = -460000f, Y = 513000f, Z = -48148f,
                    AnchorX = -460000f, AnchorY = 513000f, AnchorZ = -48148f,
                    HasPlaintextPosition = false,
                    ActiveWeaponSlot = 0,
                    MaxHp = 5562, CurrentHp = 5562, MaxMp = 3000, CurrentMp = 3000, MaxStamina = 3000, CurrentStamina = 3000
                };
                string slot1Weapon = weapon == "Greatsword" ? "Sword" : "Greatsword";
                ItemTemplateEntity weaponItem = catalog.Items.Values.First(i => i.WeaponType.Equals(weapon, StringComparison.OrdinalIgnoreCase));
                ItemTemplateEntity slot1Item = catalog.Items.Values.First(i => i.WeaponType.Equals(slot1Weapon, StringComparison.OrdinalIgnoreCase));
                LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, repo, 0, weaponItem.ItemId);
                LibertyCore.World.OpenWorld.OpenWorldRpgService.TryEquipWeapon(session, repo, 1, slot1Item.ItemId);
                NpcRuntimeState wolf = (await router.SpawnCatalogNpcAsync(session, 1000022, session.X + 200.0f, session.Y, session.Z, hostileOverride: true, outbound.Writer, CancellationToken.None))!;
                session.CurrentTargetEntityId = wolf.EntityId;
                DrainUnpacked(outbound);

                (uint primeBase, List<uint> buttons, uint defBase) = equipHandler.ResolveWeaponHotbarFromCatalog(weapon);
                Assert(primeBase != 0u && buttons.Count == 4 && defBase != 0u,
                    $"{weapon} hotbar must resolve prime + 4 buttons + defense from skill_sets.json, got prime=0x{primeBase:X8} buttons={buttons.Count} def=0x{defBase:X8}");
                uint primeVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, primeBase);
                Assert(primeVariant == firstStage, $"{weapon} prime 0x{primeBase:X8} must resolve to stage-1 variant 0x{firstStage:X8}, got 0x{primeVariant:X8}");
                uint defVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, defBase);
                Assert(defVariant != defBase, $"{weapon} Q defense 0x{defBase:X8} must resolve to a catalog variant");

                // Bar 0x12346878 must contain prime + 4 active buttons + defense with real variants (never 1).
                ZoneActiveSkillBarNotify bar = equipHandler.BuildActiveSkillBar(session, unlockAll: true, hotbarOnly: true);
                Assert(bar.Entries.Count == 10, $"{weapon} dynamic bar must have 10 entries (prime + 4+4 buttons + defense), got {bar.Entries.Count}");
                Assert(bar.Entries[0].SkillId == primeBase && bar.Entries[0].EquippedVariantOrFlag == firstStage && bar.Entries[0].UnknownField3 == 1,
                    $"{weapon} bar entry 0 must be prime 0x{primeBase:X8} variant 0x{firstStage:X8}, got 0x{bar.Entries[0].SkillId:X8}/0x{bar.Entries[0].EquippedVariantOrFlag:X8}");
                var buttonVariants = new uint[4];
                for (int bi = 0; bi < 4; bi++)
                {
                    uint baseHash = buttons[bi];
                    uint variant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, baseHash);
                    buttonVariants[bi] = variant;
                    int catalogId = LibertyCore.World.Combat.SkillCatalogResolver.ResolveCatalogId(catalog, variant);
                    Assert(variant != baseHash && catalogId > 0 && catalog.Skills.TryGetValue(catalogId, out SkillTemplateEntity? btnTpl) &&
                           btnTpl.WeaponType.Equals(weapon, StringComparison.OrdinalIgnoreCase),
                        $"{weapon} kButton0{bi + 1} base 0x{baseHash:X8} must resolve to a {weapon} catalog variant, got 0x{variant:X8} (catalog {catalogId})");
                    Assert(bar.Entries.Any(e => e.SkillId == baseHash && e.EquippedVariantOrFlag == variant && e.UnknownField6 == 0),
                        $"{weapon} bar must list kButton0{bi + 1} 0x{baseHash:X8} with variant 0x{variant:X8} unlocked");
                }
                Assert(bar.Entries.Any(e => e.SkillId == defBase && e.EquippedVariantOrFlag == defVariant),
                    $"{weapon} bar must list Q defense 0x{defBase:X8} with variant 0x{defVariant:X8}");

                // Every active skill row (all kButton01..12 hotbar/skill-menu entries + prime + defense) in the weapon's
                // SkillSet must resolve to a real catalog variant when skills.json has a matching row.
                string setRowId = weapon switch { "Greatsword" => "Weapon_Sword2h", "Longbow" => "Weapon_Bow", _ => $"Weapon_{weapon}" };
                int resolvedActiveRows = 0, missingCatalogRows = 0;
                foreach (SkillSetEntity setRow in catalog.SkillSets ?? [])
                {
                    if (!string.Equals(setRow.SkillSetId, setRowId, StringComparison.OrdinalIgnoreCase) ||
                        setRow.WireSkillHash <= 0 ||
                        !(setRow.SlotAffinity.StartsWith("kButton", StringComparison.OrdinalIgnoreCase) ||
                          setRow.SlotAffinity.Equals("kPrimeSkill", StringComparison.OrdinalIgnoreCase) ||
                          setRow.SlotAffinity.Equals("kDefenseAction", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    bool hasCatalogRow = LibertyCore.World.Combat.SkillCatalogResolver.EnumerateSkillKeyCandidates(setRow.SkillIdKey)
                        .Any(catalogSkillKeys.Contains);
                    if (!hasCatalogRow)
                    {
                        missingCatalogRows++;
                        continue;
                    }

                    uint baseHash = unchecked((uint)setRow.WireSkillHash);
                    uint variant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, baseHash);
                    Assert(variant != baseHash && LibertyCore.World.Combat.SkillCatalogResolver.ResolveCatalogId(catalog, variant) > 0,
                        $"{weapon} active skill row {setRow.SlotAffinity} {setRow.SkillIdKey} base 0x{baseHash:X8} must resolve to a catalog variant");
                    resolvedActiveRows++;
                }

                Assert(resolvedActiveRows >= 15 && missingCatalogRows == (weapon == "Staff" ? 1 : 0),
                    $"{weapon} SkillSet active rows: resolved={resolvedActiveRows}, missingCatalog={missingCatalogRows} (only Staff GlobalCoolDownBuff lacks a skills.json row)");
                int weaponSkillCount = LibertyCore.World.Combat.SkillDefinitionRegistry.Default.GetWeaponSkills(weapon).Count;
                Assert(weaponSkillCount >= 5, $"{weapon} hydrated registry weapon bindings must be non-empty, got {weaponSkillCount}");

                byte[] MakeCast(uint baseHash, uint variant, ulong targetId) =>
                    new ZoneActionOrSkillCastRequest
                    {
                        BaseSkillHash = baseHash,
                        SkillHash = variant,
                        Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
                        TargetPosition = new WorldVector3 { X = wolf.X, Y = wolf.Y, Z = wolf.Z },
                        TargetEntityId = targetId
                    }.ToByteArray();
                void ResetCast(bool clearTarget)
                {
                    session.PendingPlayerHits.Clear();
                    session.ActionLockUntilUtc = DateTimeOffset.MinValue;
                    session.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
                    session.LastSkillCastUtc = DateTimeOffset.MinValue;
                    session.AutoAttackBlockedUntilUtc = DateTimeOffset.MinValue;
                    session.CurrentMp = 3000;
                    session.CurrentStamina = 3000;
                    session.CurrentHp = 5562;
                    session.CurrentTargetEntityId = clearTarget ? 0UL : wolf.EntityId;
                    wolf.CurrentHp = wolf.MaxHp;
                    wolf.StunnedUntilUtc = DateTimeOffset.MinValue;
                    wolf.BoundUntilUtc = DateTimeOffset.MinValue;
                }

                // LMB trigger drives the real stage chain (Greatsword 4-chain, Longbow 3-chain, others from skill_sets rows).
                uint[] triggerExpect = [firstStage, secondStage];
                for (int step = 0; step < 2; step++)
                {
                    ResetCast(clearTarget: false);
                    await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneSkillTriggerC2S, TriggerPayload(primeBase)), outbound.Writer, CancellationToken.None);
                    IReadOnlyList<RawPacketFrame> tf = DrainUnpacked(outbound);
                    ZoneEntityCombatStateNotify? ts = tf.Where(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C)
                        .Select(f => ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span))
                        .FirstOrDefault(c => c.StateHash == triggerExpect[step]);
                    Assert(ts is not null, $"{weapon} LMB trigger #{step + 1} must cast variant 0x{triggerExpect[step]:X8}");
                    SkillTemplateEntity? stageTpl = catalog.Skills.GetValueOrDefault(LibertyCore.World.Combat.SkillCatalogResolver.ResolveCatalogId(catalog, triggerExpect[step]));
                    if (stageTpl is { TimerAMs: > 0 })
                    {
                        Assert(ts!.TimerA == stageTpl.TimerAMs, $"{weapon} LMB trigger #{step + 1} TimerA must be {stageTpl.TimerAMs}, got {ts!.TimerA}");
                    }
                    if (step == 0)
                    {
                        ZoneActiveSkillBarNotify? nextBar = tf.Where(f => f.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C)
                            .Select(f => ZoneActiveSkillBarNotify.Parser.ParseFrom(f.Payload.Span))
                            .FirstOrDefault();
                        Assert(nextBar is not null && nextBar.Entries.Any(e => e.SkillId == primeBase && e.EquippedVariantOrFlag == secondStage),
                            $"{weapon} LMB trigger must announce next chain variant 0x{secondStage:X8} in 0x12346878");
                    }
                }

                // Hotbar 1-4: every C2S variant casts, costs catalog MP, and applies either a hit (damage) or self-cast effects.
                for (int bi = 0; bi < 4; bi++)
                {
                    uint variant = buttonVariants[bi];
                    bool expectsSelfCast = bi == selfCastButton;
                    ResetCast(clearTarget: expectsSelfCast);
                    if (expectsSelfCast)
                    {
                        session.CurrentHp = 3000;
                    }
                    ulong targetId = expectsSelfCast ? session.EntityId : wolf.EntityId;
                    await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, MakeCast(buttons[bi], variant, targetId)), outbound.Writer, CancellationToken.None);
                    IReadOnlyList<RawPacketFrame> frames = DrainUnpacked(outbound);
                    ZoneEntityCombatStateNotify? castState = frames.Where(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C)
                        .Select(f => ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span))
                        .FirstOrDefault(c => c.StateHash == variant);
                    Assert(castState is not null, $"{weapon} hotbar #{bi + 1} (0x{variant:X8}) must cast with StateHash equal to the C2S variant");
                    int catalogId = LibertyCore.World.Combat.SkillCatalogResolver.ResolveCatalogId(catalog, variant);
                    SkillTemplateEntity tpl = catalog.Skills[catalogId];
                    SkillEffectEntity eff = catalog.SkillEffects?[catalogId] ?? new SkillEffectEntity();
                    int expectedMp = eff.MpCost > 0 ? eff.MpCost : tpl.ManaCost;
                    Assert(3000 - session.CurrentMp == expectedMp,
                        $"{weapon} hotbar #{bi + 1} must cost {expectedMp} MP from catalog, spent {3000 - session.CurrentMp}");
                    if (expectsSelfCast)
                    {
                        Assert(session.PendingPlayerHits.Count == 0,
                            $"{weapon} hotbar #{bi + 1} is a friendly self-cast and must not schedule hostile hits, got {session.PendingPlayerHits.Count}");
                        if (weapon == "Wand" && bi == 2)
                        {
                            Assert(session.CurrentHp > 3000, $"Wand Heal must heal the caster at cast, HP={session.CurrentHp}");
                        }
                    }
                    else
                    {
                        PendingPlayerSkillImpact? impact = session.PendingPlayerHits.FirstOrDefault(h => h.TargetEntityId == wolf.EntityId);
                        LibertyCore.World.Combat.SkillDefinition? def = LibertyCore.World.Combat.SkillDefinitionRegistry.Default.TryGet(variant);
                        Assert(impact is not null && impact.SkillHash == variant && def is not null && impact.EffectId == def.EffectId && impact.EffectId != 0u,
                            $"{weapon} hotbar #{bi + 1} must queue a hit with EffectId 0x{def?.EffectId:X8}, got 0x{impact?.EffectId:X8}");
                    }
                }

                // Wand Heal All (heal + damage hybrid) must still cast with no hostile target: the caster is healed
                // and no NPC hit is queued. With a hostile target the hotbar loop above already checked the hit.
                if (weapon == "Wand")
                {
                    SkillTemplateEntity healAllTpl = catalog.Skills.Values.First(s => s.NameKey.Equals("WP_WA_GR_S_HealAll", StringComparison.OrdinalIgnoreCase));
                    SkillSetEntity healAllRow = (catalog.SkillSets ?? []).First(r =>
                        string.Equals(r.SkillSetId, setRowId, StringComparison.OrdinalIgnoreCase) &&
                        LibertyCore.World.Combat.SkillCatalogResolver.EnumerateSkillKeyCandidates(r.SkillIdKey).Any(c => c.Equals("WP_WA_GR_S_HealAll", StringComparison.OrdinalIgnoreCase)));
                    uint healAllBase = unchecked((uint)healAllRow.WireSkillHash);
                    uint healAllVariant = LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, healAllBase);
                    Assert(healAllVariant == unchecked((uint)healAllTpl.SkillId * 2u),
                        $"Wand Heal All base 0x{healAllBase:X8} must resolve to 0x{(uint)healAllTpl.SkillId * 2u:X8}, got 0x{healAllVariant:X8}");
                    ResetCast(clearTarget: true);
                    wolf.CurrentHp = 0;
                    session.CurrentHp = 1000;
                    await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                        MakeCast(healAllBase, healAllVariant, session.EntityId)), outbound.Writer, CancellationToken.None);
                    IReadOnlyList<RawPacketFrame> hFrames = DrainUnpacked(outbound);
                    Assert(hFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C &&
                           ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash == healAllVariant),
                        $"Wand Heal All (0x{healAllVariant:X8}) must cast with no hostile target");
                    Assert(session.CurrentHp > 1000,
                        $"Wand Heal All must heal the caster with no hostile target, HP={session.CurrentHp}");
                    Assert(session.PendingPlayerHits.Count == 0,
                        $"Wand Heal All with no hostile target must not queue hits, got {session.PendingPlayerHits.Count}");
                }

                // Re-clicking hotbar 4 right away must reject on cooldown without MP loss or a second cast state.
                ResetCast(clearTarget: false);
                int seqBefore = session.CastSequence;
                await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, MakeCast(buttons[3], buttonVariants[3], wolf.EntityId)), outbound.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> cdFrames = DrainUnpacked(outbound);
                Assert(!cdFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C && ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash == buttonVariants[3]) &&
                       session.CastSequence == seqBefore && session.CurrentMp == 3000 &&
                       cdFrames.Any(f => f.Opcode == WorldOpcodes.ZoneSkillCastEndNotifyS2C),
                    $"{weapon} repeated hotbar #4 click must reject on cooldown cleanly");

                // Q defense action: casts with its resolved variant, costs catalog stamina (35) and no MP.
                ResetCast(clearTarget: true);
                await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, MakeCast(defBase, defVariant, session.EntityId)), outbound.Writer, CancellationToken.None);
                IReadOnlyList<RawPacketFrame> defFrames = DrainUnpacked(outbound);
                Assert(defFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C &&
                       ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash == defVariant),
                    $"{weapon} Q defense 0x{defBase:X8} must cast with variant 0x{defVariant:X8}");
                Assert(session.CurrentMp == 3000, $"{weapon} Q defense must cost 0 MP, spent {3000 - session.CurrentMp}");
                int defCatalogId = LibertyCore.World.Combat.SkillCatalogResolver.ResolveCatalogId(catalog, defVariant);
                int defStamina = (catalog.SkillEffects?[defCatalogId] ?? new SkillEffectEntity()).StaminaCost;
                Assert(3000 - session.CurrentStamina == defStamina,
                    $"{weapon} Q defense must cost {defStamina} stamina from catalog, spent {3000 - session.CurrentStamina}");

                // Off-bar friendly-tagged ATTACK skills (no damage => self-cast, but these carry real Direct_Damage
                // descriptors) must still target and hit the selected wolf instead of being treated as self-cast.
                string? friendlyDamageKey = weapon switch
                {
                    "Bow" => "WP_BO_S_DoubleShot",
                    "Sword" => "WP_SW_SH_S_ShieldThrow",
                    "Crossbow" => "WP_CR_ElementalBolt",
                    "Dagger" => "WP_DA_DA_S_ShadowChaser",
                    _ => null
                };
                if (friendlyDamageKey is not null)
                {
                    SkillTemplateEntity fdTpl = catalog.Skills.Values.First(s => s.NameKey.Equals(friendlyDamageKey, StringComparison.OrdinalIgnoreCase));
                    SkillSetEntity fdRow = (catalog.SkillSets ?? []).First(r =>
                        string.Equals(r.SkillSetId, setRowId, StringComparison.OrdinalIgnoreCase) &&
                        LibertyCore.World.Combat.SkillCatalogResolver.EnumerateSkillKeyCandidates(r.SkillIdKey).Any(c => c.Equals(friendlyDamageKey, StringComparison.OrdinalIgnoreCase)));
                    uint fdBase = unchecked((uint)fdRow.WireSkillHash);
                    uint fdVariant = unchecked((uint)fdTpl.SkillId * 2u);
                    Assert(LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, fdBase) == fdVariant,
                        $"{weapon} {friendlyDamageKey} base 0x{fdBase:X8} must resolve to 0x{fdVariant:X8}");
                    ResetCast(clearTarget: false);
                    await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S, MakeCast(fdBase, fdVariant, wolf.EntityId)), outbound.Writer, CancellationToken.None);
                    IReadOnlyList<RawPacketFrame> fdFrames = DrainUnpacked(outbound);
                    Assert(fdFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C &&
                           ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash == fdVariant),
                        $"{weapon} {friendlyDamageKey} must cast with variant 0x{fdVariant:X8}");
                    PendingPlayerSkillImpact? fdImpact = session.PendingPlayerHits.FirstOrDefault(h => h.TargetEntityId == wolf.EntityId && h.SkillHash == fdVariant);
                    Assert(fdImpact is not null,
                        $"{weapon} friendly-tagged damage skill {friendlyDamageKey} must hit the selected wolf (not self-cast), pending={session.PendingPlayerHits.Count}");
                }

                // Ground-targeted (target-area) skills: Staff kButton01 (WP_ST_S_WideAreaAttack_Hero_1) and kButton02
                // (WP_ST_S_WideAreaDebuffAttack_Hero) are CastRange_TargetAreaRange_Magic. Cast #8 is the ground aim
                // point: the cast must NOT snap PositionOnly to the mob, OwnerOrFlag is 1, hits use a circle around
                // the ground point, and descriptor-less rows borrow base descriptors (non-zero hit EffectId).
                if (weapon == "Staff")
                {
                    NpcRuntimeState wolf2 = (await router.SpawnCatalogNpcAsync(session, 1000022, session.X + 450.0f, session.Y, session.Z, hostileOverride: true, outbound.Writer, CancellationToken.None))!;
                    DrainUnpacked(outbound);
                    session.NoCooldown = true;
                    foreach (int gtIdx in new[] { 0, 1 })
                    {
                        uint gtVariant = buttonVariants[gtIdx];
                        int gtCatalogId = LibertyCore.World.Combat.SkillCatalogResolver.ResolveCatalogId(catalog, gtVariant);
                        SkillTemplateEntity gtTpl = catalog.Skills[gtCatalogId];
                        Assert(gtTpl.ValidRangeKey.Contains("TargetAreaRange", StringComparison.OrdinalIgnoreCase),
                            $"Staff kButton0{gtIdx + 1} must be target-area (valid_range_key={gtTpl.ValidRangeKey})");
                        LibertyCore.World.Combat.SkillDefinition gtDef = LibertyCore.World.Combat.SkillDefinitionRegistry.Default.TryGet(gtVariant)!;
                        Assert(gtDef is not null && gtDef.Area.GroundTargeted && gtDef.Area.Shape == LibertyCore.World.Combat.SkillAreaShape.Circle &&
                               gtDef.Area.RadiusOrLengthCm >= 250f && gtDef.Area.MaxTargets > 1,
                            $"Staff kButton0{gtIdx + 1} must have a ground-targeted circle area, got {gtDef?.Area}");
                        Assert(gtDef!.EffectId != 0u && gtDef.EffectId != gtVariant,
                            $"Staff kButton0{gtIdx + 1} must resolve a real hit EffectId from borrowed base descriptors, got 0x{gtDef.EffectId:X8}");

                        // Aim far from both wolves (900cm ahead: 450cm+ from the nearest wolf at +450): no hits.
                        float farAimX = session.X + 900.0f;
                        ResetCast(clearTarget: false);
                        await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                            new ZoneActionOrSkillCastRequest
                            {
                                BaseSkillHash = buttons[gtIdx],
                                SkillHash = gtVariant,
                                Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
                                TargetPosition = new WorldVector3 { X = farAimX, Y = session.Y, Z = session.Z },
                                TargetEntityId = wolf.EntityId
                            }.ToByteArray()), outbound.Writer, CancellationToken.None);
                        IReadOnlyList<RawPacketFrame> farFrames = DrainUnpacked(outbound);
                        ZoneEntityCombatStateNotify? farState = farFrames.Where(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C)
                            .Select(f => ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span))
                            .FirstOrDefault(c => c.StateHash == gtVariant);
                        Assert(farState is not null, $"Staff kButton0{gtIdx + 1} ground cast must emit combat state 0x{gtVariant:X8}");
                        Assert(MathF.Abs(farState!.PositionOnly.Position.X - farAimX) < 1.0f &&
                               MathF.Abs(farState.PositionOnly.Position.Y - session.Y) < 1.0f,
                            $"Staff kButton0{gtIdx + 1} PositionOnly must be the cast #8 ground aim X={farAimX}, got ({farState.PositionOnly.Position.X}, {farState.PositionOnly.Position.Y})");
                        Assert(farState.OwnerOrFlag == 1UL, $"Staff kButton0{gtIdx + 1} ground cast must not snap OwnerOrFlag to the mob, got {farState.OwnerOrFlag}");
                        Assert(session.PendingPlayerHits.Count == 0,
                            $"Staff kButton0{gtIdx + 1} aimed at empty ground must not hit far wolves, got {session.PendingPlayerHits.Count} hits");

                        // Aim between the two wolves (session.X+300: wolf1 at +200 is 100cm away, wolf2 at +450 is 150cm away).
                        ResetCast(clearTarget: false);
                        await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                            new ZoneActionOrSkillCastRequest
                            {
                                BaseSkillHash = buttons[gtIdx],
                                SkillHash = gtVariant,
                                Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
                                TargetPosition = new WorldVector3 { X = session.X + 300.0f, Y = session.Y, Z = session.Z },
                                TargetEntityId = wolf.EntityId
                            }.ToByteArray()), outbound.Writer, CancellationToken.None);
                        IReadOnlyList<RawPacketFrame> nearFrames = DrainUnpacked(outbound);
                        ZoneEntityCombatStateNotify? nearState = nearFrames.Where(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C)
                            .Select(f => ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span))
                            .FirstOrDefault(c => c.StateHash == gtVariant);
                        Assert(nearState is not null && MathF.Abs(nearState.PositionOnly.Position.X - (session.X + 300.0f)) < 1.0f,
                            $"Staff kButton0{gtIdx + 1} ground cast PositionOnly must stay at aim X={session.X + 300.0f}");
                        Assert(session.PendingPlayerHits.Any(h => h.TargetEntityId == wolf.EntityId && h.SkillHash == gtVariant) &&
                               session.PendingPlayerHits.Any(h => h.TargetEntityId == wolf2.EntityId && h.SkillHash == gtVariant),
                            $"Staff kButton0{gtIdx + 1} ground circle must hit BOTH wolves around the aim point (pending={session.PendingPlayerHits.Count})");
                        foreach (PendingPlayerSkillImpact gh in session.PendingPlayerHits)
                        {
                            Assert(gh.EffectId == gtDef.EffectId && gh.EffectId != 0u && gh.EffectId != gtVariant,
                                $"Staff kButton0{gtIdx + 1} ground hit EffectId must be 0x{gtDef.EffectId:X8}, got 0x{gh.EffectId:X8}");
                        }

                        // Range is checked against the ground aim point: 2500cm is beyond range 1600 + tolerance.
                        ResetCast(clearTarget: false);
                        await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                            new ZoneActionOrSkillCastRequest
                            {
                                BaseSkillHash = buttons[gtIdx],
                                SkillHash = gtVariant,
                                Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
                                TargetPosition = new WorldVector3 { X = session.X + 2500.0f, Y = session.Y, Z = session.Z },
                                TargetEntityId = wolf.EntityId
                            }.ToByteArray()), outbound.Writer, CancellationToken.None);
                        IReadOnlyList<RawPacketFrame> farRejectFrames = DrainUnpacked(outbound);
                        Assert(!farRejectFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C &&
                               ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash == gtVariant) &&
                               session.PendingPlayerHits.Count == 0,
                            $"Staff kButton0{gtIdx + 1} ground cast 2500cm away must reject OutOfRange without hits");
                    }

                    // Staff Firecombo (WP_ST_S_Firecombo): 1 initial hit + 10 numbered Call_Child bombs = 11 hits.
                    SkillSetEntity fcRow = (catalog.SkillSets ?? []).First(r =>
                        string.Equals(r.SkillSetId, setRowId, StringComparison.OrdinalIgnoreCase) &&
                        LibertyCore.World.Combat.SkillCatalogResolver.EnumerateSkillKeyCandidates(r.SkillIdKey).Any(c => c.Equals("WP_ST_S_Firecombo", StringComparison.OrdinalIgnoreCase)));
                    uint fcBase = unchecked((uint)fcRow.WireSkillHash);
                    uint fcVariant = 968448408u * 2u;
                    Assert(LibertyCore.World.Combat.SkillCatalogResolver.ResolveVariantWireHash(catalog, fcBase) == fcVariant,
                        $"Staff Firecombo base 0x{fcBase:X8} must resolve to 0x{fcVariant:X8}");
                    ResetCast(clearTarget: false);
                    await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                        MakeCast(fcBase, fcVariant, wolf.EntityId)), outbound.Writer, CancellationToken.None);
                    IReadOnlyList<RawPacketFrame> fcFrames = DrainUnpacked(outbound);
                    ZoneEntityCombatStateNotify? fcState = fcFrames.Where(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C)
                        .Select(f => ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span))
                        .FirstOrDefault(c => c.StateHash == fcVariant);
                    int fcHits = session.PendingPlayerHits.Count(h => h.TargetEntityId == wolf.EntityId && h.SkillHash == fcVariant);
                    Assert(fcState is not null && fcState.TimerA == 2700, $"Staff Firecombo must cast with TimerA=2700, got {fcState?.TimerA}");
                    Assert(3000 - session.CurrentMp == 300, $"Staff Firecombo must cost 300 MP from catalog, spent {3000 - session.CurrentMp}");
                    Assert(fcHits == 11, $"Staff Firecombo must queue 11 serial bomb hits (1 initial + 10 Call_Child bombs), got {fcHits}");

                    // Staff kButton02 (Frost Smokescreen) has Continuous_Damage descriptors: the landed hit must schedule
                    // 4 one-second DoT ticks that deal damage and do not block other casts/cast-end cleanup.
                    ResetCast(clearTarget: false);
                    wolf.MaxHp = 200000;
                    wolf.CurrentHp = 200000;
                    uint dotVariant = buttonVariants[1];
                    await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                        MakeCast(buttons[1], dotVariant, wolf.EntityId)), outbound.Writer, CancellationToken.None);
                    DrainUnpacked(outbound);
                    PendingPlayerSkillImpact? dotHitSource = session.PendingPlayerHits.FirstOrDefault(h => h.TargetEntityId == wolf.EntityId && h.SkillHash == dotVariant && !h.IsDotTick);
                    Assert(dotHitSource is not null, "Staff kButton02 must queue a direct hit on the wolf before DoT ticks");
                    InvokeStepPendingPlayerHits(sim, session, outbound.Writer, dotHitSource!.DueAtUtc.AddMilliseconds(1));
                    DrainUnpacked(outbound);
                    int dotHpAfterHit = wolf.CurrentHp;
                    List<PendingPlayerSkillImpact> dotTicks = session.PendingPlayerHits
                        .Where(h => h.IsDotTick && h.TargetEntityId == wolf.EntityId && h.SkillHash == dotVariant).ToList();
                    Assert(dotHpAfterHit < 200000, $"Staff kButton02 direct hit must deal damage, HP still {dotHpAfterHit}");
                    Assert(dotTicks.Count == 4, $"Staff kButton02 must schedule 4 one-second DoT ticks, got {dotTicks.Count}");
                    Assert(dotTicks.All(t => t.EffectId != 0u && t.EffectId != dotVariant),
                        "Staff kButton02 DoT ticks must use the Continuous_Damage descriptor EffectId, not the skill hash");

                    // Pending DoT ticks must not block a new cast (HasPendingDirectHits ignores IsDotTick).
                    await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneActionOrSkillCastC2S,
                        MakeCast(buttons[0], buttonVariants[0], wolf.EntityId)), outbound.Writer, CancellationToken.None);
                    IReadOnlyList<RawPacketFrame> castWhileDotFrames = DrainUnpacked(outbound);
                    Assert(castWhileDotFrames.Any(f => f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C &&
                           ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload.Span).StateHash == buttonVariants[0]),
                        "A new cast must succeed while only DoT ticks are pending");
                    Assert(session.PendingPlayerHits.Any(h => !h.IsDotTick && h.SkillHash == buttonVariants[0]),
                        "A new cast while DoT ticks are pending must queue its own direct hit");
                    Assert(dotTicks.All(t => session.PendingPlayerHits.Any(h => h.IsDotTick && h.TargetEntityId == t.TargetEntityId && h.SkillHash == t.SkillHash)),
                        "New cast while DoT ticks are pending must not drop the existing DoT ticks");

                    InvokeStepPendingPlayerHits(sim, session, outbound.Writer, dotHitSource.DueAtUtc.AddSeconds(6));
                    DrainUnpacked(outbound);
                    Assert(wolf.CurrentHp < dotHpAfterHit, $"Staff kButton02 DoT ticks must deal damage over time, HP {dotHpAfterHit} -> {wolf.CurrentHp}");
                    Assert(!session.PendingPlayerHits.Any(h => h.IsDotTick && h.TargetEntityId == wolf.EntityId && h.SkillHash == dotVariant),
                        "Staff kButton02 DoT ticks must be consumed after the 4s duration");
                    session.NoCooldown = false;
                }
            }
        });

        Console.WriteLine("======================================================================");
        Console.WriteLine($" Result: {_passed} passed, {_skipped} skipped (missing fixture), {_failed} failed");
        Console.WriteLine("======================================================================");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task<(WorldPacketRouter Router, WorldSimulationEngine Sim, WorldSessionState Session, Channel<RawPacketFrame> Outbound, InMemoryCharacterRepository CharRepo)>
        CreateEnteredTutorialSessionAsync()
    {
        var charRepo = new InMemoryCharacterRepository();
        var gameData = new InMemoryGameDataRepository();
        var cmdChannel = new WorldCommandChannel();
        IOptions<WorldOptions> worldOptions = Options.Create(new WorldOptions());
        var aoiGrid = new AoiGrid(worldOptions);
        var sessions = new WorldSessionRegistry();
        var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, gameData);
        var sim = new WorldSimulationEngine(
            NullLogger<WorldSimulationEngine>.Instance,
            worldOptions,
            cmdChannel,
            aoiGrid,
            sessions,
            gameData);
        var session = new WorldSessionState(Guid.NewGuid(), 11000);
        var outbound = Channel.CreateUnbounded<RawPacketFrame>();

        byte[] enterReq = new ZoneEnterRequest
        {
            SessionLabel = "Vaelor",
            Ticket = new GateWorldTransferTicket { TransferTicket = "test-ticket" }
        }.ToByteArray();
        await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
        await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
        await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
        await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneCutsceneFinishC2S, new byte[24]), outbound.Writer, CancellationToken.None);
        DrainUnpacked(outbound);
        return (router, sim, session, outbound, charRepo);
    }

    private static void InvokeStepPendingPlayerHits(WorldSimulationEngine sim, WorldSessionState session, ChannelWriter<RawPacketFrame> writer, DateTimeOffset now)
    {
        MethodInfo method = typeof(WorldSimulationEngine).GetMethod("StepPendingPlayerHits", BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(sim, [session, writer, now]);
    }

    private static void InvokeStepTutorialNpcAi(WorldSimulationEngine sim, WorldSessionState session, ChannelWriter<RawPacketFrame> writer, DateTimeOffset now)
    {
        MethodInfo method = typeof(WorldSimulationEngine).GetMethod("StepTutorialNpcAi", BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(sim, [session, writer, now]);
    }

    private static IReadOnlyList<RawPacketFrame> DrainUnpacked(Channel<RawPacketFrame> outbound)
    {
        var list = new List<RawPacketFrame>();
        while (outbound.Reader.TryRead(out RawPacketFrame f))
        {
            list.Add(f);
        }

        return PcapNgWorldStreamReader.UnpackOutboundFrames(list);
    }

    private static byte[] CastPayload(uint baseSkillHash, uint skillHash, ulong targetEntityId = 1UL) =>
        new ZoneActionOrSkillCastRequest
        {
            BaseSkillHash = baseSkillHash,
            SkillHash = skillHash,
            TargetEntityId = targetEntityId
        }.ToByteArray();

    private static byte[] BasicCastPayload(uint variantHash = 1895908316u, ulong targetEntityId = 1UL) =>
        CastPayload(1897506892u, variantHash, targetEntityId);

    private static byte[] TriggerPayload(uint baseSkillHash = 1897506892u) =>
        new ZoneSkillTriggerRequest { BaseSkillHash = baseSkillHash }.ToByteArray();

    private static byte[] TargetSelectPayload(ulong targetEntityId) =>
        new ZoneTargetSelectRequest { TargetEntityId = targetEntityId }.ToByteArray();

    private static async Task RunTestAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (FixtureMissingException ex)
        {
            _skipped++;
            Console.WriteLine($"[SKIP] {name}");
            Console.WriteLine($"       Fixture missing (blocked): {ex.Message}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}");
            Console.WriteLine($"       {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void DumpRetailPcapTiming(string pcapPath)
    {
        IReadOnlyList<CapturedWorldFrame> frames = PcapNgWorldStreamReader.ReadPort11000Frames(pcapPath);
        Console.WriteLine($"Total frames: {frames.Count}");

        CapturedWorldFrame? enterFrame = frames.FirstOrDefault(f => f.Direction == PacketDirection.S2C && f.Opcode == WorldOpcodes.ZonePlayerLoadResponseS2C);
        if (enterFrame is not null)
        {
            ZonePlayerLoadResponse enter = ZonePlayerLoadResponse.Parser.ParseFrom(enterFrame.Payload);
            Console.WriteLine($"=== RETAIL 0x12347F79 #47 PlayerStats (Entries={enter.Stats?.Entries.Count ?? 0}) ===");
            if (enter.Stats is not null)
            {
                foreach (ZoneStatEntry e in enter.Stats.Entries)
                {
                    if (e.BaseValue != 0 || e.BonusA != 0 || e.BonusB != 0 || e.TotalValue != 0)
                    {
                        Console.WriteLine($"  StatId={e.StatId,3}: Base={e.BaseValue}, BonusA={e.BonusA}, BonusB={e.BonusB}, Total={e.TotalValue}");
                    }
                }
            }
        }

        Console.WriteLine("=== RETAIL GATE 1 COMBAT TIMELINE (First 80 combat frames) ===");
        HashSet<uint> combatOps =
        [
            WorldOpcodes.ZoneActionOrSkillCastC2S,
            WorldOpcodes.ZoneSkillTriggerC2S,
            WorldOpcodes.ZoneEntityCombatStateNotifyS2C,
            WorldOpcodes.ZoneSkillExecSyncNotifyS2C,
            WorldOpcodes.ZoneSkillHitEffectNotifyS2C,
            WorldOpcodes.ZoneSkillCastEndNotifyS2C,
            WorldOpcodes.ZoneSkillInstanceEndNotifyS2C,
            WorldOpcodes.ZoneActiveSkillBarNotifyS2C,
            WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
            WorldOpcodes.ZoneTutorialStepNotifyS2C
        ];

        double baseTs = frames.FirstOrDefault(f => f.Opcode == WorldOpcodes.ZoneActionOrSkillCastC2S)?.TimestampMs ?? 0.0;
        double prevTs = baseTs;
        int printed = 0;
        foreach (CapturedWorldFrame f in frames)
        {
            if (f.TimestampMs < baseTs - 2000.0)
            {
                continue;
            }

            if (!combatOps.Contains(f.Opcode))
            {
                continue;
            }

            double rel = f.TimestampMs - baseTs;
            double delta = f.TimestampMs - prevTs;
            prevTs = f.TimestampMs;
            string detail = string.Empty;
            if (f.Direction == PacketDirection.S2C)
            {
                try
                {
                    if (f.Opcode == WorldOpcodes.ZoneEntityCombatStateNotifyS2C)
                    {
                        var m = ZoneEntityCombatStateNotify.Parser.ParseFrom(f.Payload);
                        detail = $"Entity={m.EntityId} Seq={m.Sequence} Slot3={m.ActionSlot3} Skill={m.StateHash} (0x{m.StateHash:X8}) TimerA={m.TimerA} TimerB={m.TimerB} Alive={m.AliveFlag}";
                    }
                    else if (f.Opcode == WorldOpcodes.ZoneSkillExecSyncNotifyS2C)
                    {
                        var m = ZoneSkillExecSyncNotify.Parser.ParseFrom(f.Payload);
                        detail = $"Entity={m.EntityId} Seq={m.Sequence} Skill={m.SkillHash} TimerMs={m.TimerMs}";
                    }
                    else if (f.Opcode == WorldOpcodes.ZoneSkillHitEffectNotifyS2C)
                    {
                        var m = ZoneSkillHitEffectNotify.Parser.ParseFrom(f.Payload);
                        detail = $"Attacker={m.AttackerEntityId} Target={m.TargetEntityId} Seq={m.CastSequence} Skill={m.SkillHash} Effect={m.EffectId} Dmg={m.AppliedDamage?.Value} HitTimeMs={m.HitTimeMs} React={m.ReactionFlags}";
                    }
                    else if (f.Opcode == WorldOpcodes.ZoneSkillCastEndNotifyS2C)
                    {
                        var m = ZoneSkillCastEndNotify.Parser.ParseFrom(f.Payload);
                        detail = $"Entity={m.EntityId} Flag2={m.Flag2}";
                    }
                    else if (f.Opcode == WorldOpcodes.ZoneSkillInstanceEndNotifyS2C)
                    {
                        var m = ZoneSkillInstanceEndNotify.Parser.ParseFrom(f.Payload);
                        detail = $"InstanceHash={m.InstanceHash} Flag2={m.Flag2}";
                    }
                    else if (f.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C)
                    {
                        var m = ZoneActiveSkillBarNotify.Parser.ParseFrom(f.Payload);
                        var auto = m.Entries.FirstOrDefault(e => e.UnknownField3 == 1);
                        detail = $"Entries={m.Entries.Count} Auto={(auto is null ? "none" : $"{auto.SkillId}->{auto.EquippedVariantOrFlag}")}";
                    }
                    else if (f.Opcode == WorldOpcodes.ZoneTutorialStepNotifyS2C)
                    {
                        var m = ZoneTutorialStepNotify.Parser.ParseFrom(f.Payload);
                        detail = $"Step={m.StepName}";
                    }
                }
                catch (Exception ex)
                {
                    detail = $"parse-err:{ex.Message}";
                }
            }

            Console.WriteLine($"  [{f.SequenceIndex,4}] t={rel,8:F1}ms (d={delta,6:F1}ms) {f.Direction,-3} 0x{f.Opcode:X8} ({f.Payload.Length,3}B) {detail}");
            if (++printed >= 140)
            {
                break;
            }
        }
    }

    private static async Task DiffRetailSkillSetAsync(string pcapPath)
    {
        IReadOnlyList<CapturedWorldFrame> retail = PcapNgWorldStreamReader.ReadPort11000Frames(pcapPath);

        var charRepo = new InMemoryCharacterRepository();
        var gameData = new InMemoryGameDataRepository();
        var cmdChannel = new WorldCommandChannel();
        var router = new WorldPacketRouter(NullLogger<WorldPacketRouter>.Instance, charRepo, cmdChannel, gameData);
        var session = new WorldSessionState(Guid.NewGuid(), 11000);
        var outbound = Channel.CreateUnbounded<RawPacketFrame>();
        byte[] enterReq = new ZoneEnterRequest
        {
            SessionLabel = "Vaelor",
            Ticket = new GateWorldTransferTicket { TransferTicket = "diff-ticket" }
        }.ToByteArray();
        await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneEnterRequestC2S, enterReq), outbound.Writer, CancellationToken.None);
        await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapEnterAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
        await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneMapLoadedAckC2S, ReadOnlyMemory<byte>.Empty), outbound.Writer, CancellationToken.None);
        await router.HandleFrameAsync(session, new RawPacketFrame(WorldOpcodes.ZoneCutsceneFinishC2S, new byte[24]), outbound.Writer, CancellationToken.None);
        IReadOnlyList<RawPacketFrame> local = DrainUnpacked(outbound);

        Console.WriteLine("=== RETAIL 0x12346878 (ZoneActiveSkillBarNotify) [first 3 occurrences] ===");
        foreach (CapturedWorldFrame f in retail.Where(x => x.Direction == PacketDirection.S2C && x.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C).Take(3))
        {
            var m = ZoneActiveSkillBarNotify.Parser.ParseFrom(f.Payload);
            Console.WriteLine($"  [{f.SequenceIndex}] ({f.Payload.Length}B) Preset={m.PresetId} Entries={m.Entries.Count}:");
            for (int i = 0; i < Math.Min(15, m.Entries.Count); i++)
            {
                var e = m.Entries[i];
                Console.WriteLine($"    [{i,2}] SkillId={e.SkillId} (0x{e.SkillId:X8}) Var={e.EquippedVariantOrFlag} (0x{e.EquippedVariantOrFlag:X8}) f3={e.UnknownField3} f6={e.UnknownField6}");
            }
        }

        Console.WriteLine("=== LOCAL 0x12346878 (ZoneActiveSkillBarNotify) [all occurrences] ===");
        int lidx = 0;
        foreach (RawPacketFrame f in local.Where(x => x.Opcode == WorldOpcodes.ZoneActiveSkillBarNotifyS2C))
        {
            var m = ZoneActiveSkillBarNotify.Parser.ParseFrom(f.Payload.Span);
            Console.WriteLine($"  [local #{lidx++}] ({f.Payload.Length}B) Preset={m.PresetId} Entries={m.Entries.Count}:");
            for (int i = 0; i < Math.Min(15, m.Entries.Count); i++)
            {
                var e = m.Entries[i];
                Console.WriteLine($"    [{i,2}] SkillId={e.SkillId} (0x{e.SkillId:X8}) Var={e.EquippedVariantOrFlag} (0x{e.EquippedVariantOrFlag:X8}) f3={e.UnknownField3} f6={e.UnknownField6}");
            }
        }

        uint[] compareOps =
        [
            WorldOpcodes.ZoneQuickslotBarPresetsNotifyS2C,
            WorldOpcodes.ZoneEquipmentLoadoutNotifyS2C,
            WorldOpcodes.ZoneGameplaySettingsNotifyS2C,
            WorldOpcodes.ZoneActiveSkillGroupNotifyS2C
        ];
        foreach (uint op in compareOps)
        {
            CapturedWorldFrame? rf = retail.FirstOrDefault(x => x.Direction == PacketDirection.S2C && x.Opcode == op);
            RawPacketFrame? lf = local.FirstOrDefault(x => x.Opcode == op);
            bool exact = rf is not null && lf is not null && rf.Payload.AsSpan().SequenceEqual(lf.Value.Payload.Span);
            Console.WriteLine($"  Opcode 0x{op:X8}: Retail={rf?.Payload.Length ?? -1}B, Local={lf?.Payload.Length ?? -1}B, ExactByteMatch={exact}");
            if (!exact && rf is not null && lf is not null)
            {
                Console.WriteLine($"    Retail hex: {Convert.ToHexString(rf.Payload.AsSpan(0, Math.Min(64, rf.Payload.Length)))}");
                Console.WriteLine($"    Local  hex: {Convert.ToHexString(lf.Value.Payload.Span[..Math.Min(64, lf.Value.Payload.Length)])}");
            }
        }
    }

    private static void ExportRetailSpawnsJson(string repoRoot, string pcapPath)
    {
        IReadOnlyList<CapturedWorldFrame> frames = PcapNgWorldStreamReader.ReadPort11000Frames(pcapPath);
        uint currentZoneId = 20202u;

        var spawnsByEntity = new Dictionary<ulong, (uint ZoneId, int TemplateId, float X, float Y, float Z, uint Yaw, int MaxHp, int Level)>();
        var waypointsByEntity = new Dictionary<ulong, List<(float X, float Y, float Z, uint Yaw, double TsMs)>>();

        foreach (CapturedWorldFrame f in frames)
        {
            if (f.Direction != PacketDirection.S2C)
            {
                continue;
            }

            if (f.Opcode == WorldOpcodes.ZoneMapEnterNotifyS2C)
            {
                try
                {
                    var map = ZoneMapEnterNotify.Parser.ParseFrom(f.Payload);
                    if (map.ZoneId > 0)
                    {
                        currentZoneId = map.ZoneId;
                    }
                }
                catch { }
            }
            else if (f.Opcode == WorldOpcodes.ZoneNpcSpawnNotifyS2C)
            {
                try
                {
                    var spawn = ZoneNpcSpawnNotify.Parser.ParseFrom(f.Payload);
                    if (spawn.EntityId == 0 || spawn.Transform?.Position is null)
                    {
                        continue;
                    }

                    WorldVector3 p = spawn.Transform.Position;
                    spawnsByEntity[spawn.EntityId] = (
                        currentZoneId,
                        spawn.NpcTemplateId,
                        p.X,
                        p.Y,
                        p.Z,
                        spawn.Transform.Heading,
                        spawn.CurrentHp > 0 ? spawn.CurrentHp : 2600,
                        spawn.Level > 0 ? spawn.Level : 1);
                }
                catch { }
            }
            else if (f.Opcode == WorldOpcodes.ZoneNpcMoveToNotifyS2C)
            {
                try
                {
                    var mv = ZoneNpcMoveToNotify.Parser.ParseFrom(f.Payload);
                    if (mv.EntityId != 0 && mv.Transform?.Position is { } p)
                    {
                        AddWaypoint(waypointsByEntity, mv.EntityId, p.X, p.Y, p.Z, mv.Transform.Heading, f.TimestampMs);
                    }
                }
                catch { }
            }
            else if (f.Opcode == WorldOpcodes.ZoneMoveSyncS2C)
            {
                try
                {
                    var mv = ZoneMoveSyncBroadcast.Parser.ParseFrom(f.Payload);
                    if (mv.EntityId != 0 && mv.State?.Position is { } p)
                    {
                        AddWaypoint(waypointsByEntity, mv.EntityId, p.X, p.Y, p.Z, mv.State.Heading, f.TimestampMs);
                    }
                }
                catch { }
            }
            else if (f.Opcode == WorldOpcodes.ZoneEntityStopS2C)
            {
                try
                {
                    var st = ZoneEntityStopBroadcast.Parser.ParseFrom(f.Payload);
                    if (st.EntityId != 0 && st.Transform?.Position is { } p)
                    {
                        AddWaypoint(waypointsByEntity, st.EntityId, p.X, p.Y, p.Z, st.Transform.Heading, f.TimestampMs);
                    }
                }
                catch { }
            }
        }

        // Cross-check with embedded world_npcs.json to include any spawns behind later gates not seen in PCAP
        var dtSpawns = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader()
            .LoadWorldCatalogAsync(CancellationToken.None)
            .GetAwaiter()
            .GetResult()
            .StaticNpcSpawns;

        foreach (var dt in dtSpawns)
        {
            ulong entityId = (ulong)dt.Id;
            if (!spawnsByEntity.ContainsKey(entityId))
            {
                spawnsByEntity[entityId] = ((uint)dt.ZoneId, dt.NpcId, dt.PosX, dt.PosY, dt.PosZ, unchecked((uint)Math.Max(0, dt.Yaw)), 2600, 1);
            }
        }

        HashSet<int> hostileTemplates = [2020018, 2020020, 20060008, 2020050, 2020016, 20060016, 2020022, 2020023];

        var entries = new List<object>();
        Console.WriteLine($"Extracted {spawnsByEntity.Count} unique NPC spawns from retail PCAP + DT_NpcSpawns.json:");
        foreach (var kv in spawnsByEntity.OrderBy(k => k.Value.ZoneId).ThenBy(k => k.Value.TemplateId).ThenBy(k => k.Key))
        {
            ulong eid = kv.Key;
            var s = kv.Value;
            bool isHostile = hostileTemplates.Contains(s.TemplateId);
            List<object> wpList = [];
            float estimatedRunSpeed = 400.0f;
            if (waypointsByEntity.TryGetValue(eid, out var rawWps) && rawWps.Count > 0)
            {
                // Deduplicate waypoints spaced >= 80cm apart and estimate retail move speed from consecutive timestamps
                float lastX = s.X, lastY = s.Y, lastZ = s.Z;
                double lastTs = rawWps[0].TsMs;
                wpList.Add(new { x = MathF.Round(s.X, 2), y = MathF.Round(s.Y, 2), z = MathF.Round(s.Z, 2) });
                var speeds = new List<float>();
                foreach (var w in rawWps)
                {
                    float dx = w.X - lastX;
                    float dy = w.Y - lastY;
                    float dist = MathF.Sqrt((dx * dx) + (dy * dy));
                    double dtSec = (w.TsMs - lastTs) / 1000.0;
                    if (dist >= 80.0f && dist <= 1800.0f)
                    {
                        if (dtSec is >= 0.08 and <= 4.0)
                        {
                            float spd = (float)(dist / dtSec);
                            if (spd is >= 120.0f and <= 750.0f)
                            {
                                speeds.Add(spd);
                            }
                        }

                        wpList.Add(new { x = MathF.Round(w.X, 2), y = MathF.Round(w.Y, 2), z = MathF.Round(w.Z, 2) });
                        lastX = w.X;
                        lastY = w.Y;
                        lastZ = w.Z;
                        lastTs = w.TsMs;
                    }
                }

                if (speeds.Count > 0)
                {
                    speeds.Sort();
                    estimatedRunSpeed = MathF.Round(speeds[speeds.Count / 2], 1);
                }
            }

            float walkSpeed = MathF.Round(Math.Clamp(estimatedRunSpeed * 0.55f, 160.0f, 260.0f), 1);
            entries.Add(new
            {
                entityId = eid,
                npcTemplateId = s.TemplateId,
                zoneId = s.ZoneId,
                x = s.X,
                y = s.Y,
                z = s.Z,
                yaw = s.Yaw,
                maxHp = s.MaxHp,
                level = s.Level,
                isHostile,
                walkSpeed,
                runSpeed = estimatedRunSpeed,
                patrolWaypoints = wpList
            });

            Console.WriteLine($"  Zone={s.ZoneId} Entity={eid,10} Tpl={s.TemplateId,8} Hostile={isHostile,-5} HP={s.MaxHp,4} Pos=({s.X,10:F2}, {s.Y,9:F2}, {s.Z,9:F2}) Yaw={s.Yaw,6} WPs={wpList.Count} Walk={walkSpeed:F0} Run={estimatedRunSpeed:F0}");
        }

        string outDir = Path.Combine(repoRoot, "data", "server_data");
        Directory.CreateDirectory(outDir);
        string outPath = Path.Combine(outDir, "spawns_20212.json");
        var payload = new
        {
            source = "captures/tcp_10000-11000-11003_live_20261205_231357.pcapng + data/raw/DT_NpcSpawns.json",
            generatedAtUtc = DateTimeOffset.UtcNow,
            totalSpawns = entries.Count,
            spawns = entries
        };
        File.WriteAllText(outPath, System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Wrote {outPath} ({entries.Count} spawns).");
    }

    private static void AddWaypoint(
        Dictionary<ulong, List<(float X, float Y, float Z, uint Yaw, double TsMs)>> map,
        ulong entityId,
        float x,
        float y,
        float z,
        uint yaw,
        double tsMs)
    {
        if (!map.TryGetValue(entityId, out var list))
        {
            list = [];
            map[entityId] = list;
        }

        list.Add((x, y, z, yaw, tsMs));
    }

    private static void ExtractNpcsFromPcap(string pcapPath, string outJsonPath)
    {
        IReadOnlyList<CapturedWorldFrame> frames = PcapNgWorldStreamReader.ReadPort11000Frames(pcapPath);
        Console.WriteLine($"Read {frames.Count} frames from {pcapPath}");

        var catalog = new LibertyCore.Shared.World.EmbeddedJsonCatalogLoader()
            .LoadWorldCatalogAsync(CancellationToken.None)
            .GetAwaiter()
            .GetResult();

        uint currentZoneId = 20212u;
        var spawnsByEntity = new Dictionary<ulong, (uint ZoneId, int WireNpcId, float X, float Y, float Z, uint Yaw, int MaxHp, int Level, int Faction22, int Flag10, int Flag21)>();
        var waypointsByEntity = new Dictionary<ulong, List<(float X, float Y, float Z, uint Yaw, double TsMs)>>();
        var combatEntities = new HashSet<ulong>();

        foreach (CapturedWorldFrame f in frames)
        {
            if (f.Direction != PacketDirection.S2C)
            {
                continue;
            }

            if (f.Opcode == 0x12347A7Du)
            {
                try
                {
                    var ml = ZoneMapEnterNotify.Parser.ParseFrom(f.Payload);
                    if (ml.ZoneId > 0)
                    {
                        currentZoneId = ml.ZoneId;
                    }
                }
                catch { }
            }
            else if (f.Opcode == WorldOpcodes.ZoneNpcSpawnNotifyS2C)
            {
                try
                {
                    var sp = ZoneNpcSpawnNotify.Parser.ParseFrom(f.Payload);
                    if (sp.EntityId == 0 || sp.Transform?.Position is null)
                    {
                        continue;
                    }

                    int wireNpcId = sp.NpcTemplateId > 0 ? sp.NpcTemplateId : sp.ZoneNpcId;
                    if (wireNpcId <= 0)
                    {
                        continue;
                    }

                    int maxHp = sp.Group6?.TabId > 0 ? sp.Group6.TabId : (sp.CurrentHp > 0 ? sp.CurrentHp : 2600);
                    int level = sp.Level > 0 ? sp.Level : 1;
                    if (!spawnsByEntity.ContainsKey(sp.EntityId))
                    {
                        spawnsByEntity[sp.EntityId] = (
                            currentZoneId,
                            wireNpcId,
                            sp.Transform.Position.X,
                            sp.Transform.Position.Y,
                            sp.Transform.Position.Z,
                            sp.Transform.Heading,
                            maxHp,
                            level,
                            sp.UnknownField22,
                            sp.Flag10?.TabId ?? 0,
                            sp.Flag21?.TabId ?? 0);
                    }
                }
                catch { }
            }
            else if (f.Opcode == WorldOpcodes.ZoneNpcMoveToNotifyS2C)
            {
                try
                {
                    var mv = ZoneNpcMoveToNotify.Parser.ParseFrom(f.Payload);
                    if (mv.EntityId != 0 && mv.Transform?.Position is { } p)
                    {
                        AddWaypoint(waypointsByEntity, mv.EntityId, p.X, p.Y, p.Z, mv.Transform.Heading, f.TimestampMs);
                    }
                }
                catch { }
            }
            else if (f.Opcode == WorldOpcodes.ZoneMoveSyncS2C)
            {
                try
                {
                    var mv = ZoneMoveSyncBroadcast.Parser.ParseFrom(f.Payload);
                    if (mv.EntityId != 0 && mv.State?.Position is { } p)
                    {
                        AddWaypoint(waypointsByEntity, mv.EntityId, p.X, p.Y, p.Z, mv.State.Heading, f.TimestampMs);
                    }
                }
                catch { }
            }
            else if (f.Opcode == WorldOpcodes.ZoneEntityStopS2C)
            {
                try
                {
                    var st = ZoneEntityStopBroadcast.Parser.ParseFrom(f.Payload);
                    if (st.EntityId != 0 && st.Transform?.Position is { } p)
                    {
                        AddWaypoint(waypointsByEntity, st.EntityId, p.X, p.Y, p.Z, st.Transform.Heading, f.TimestampMs);
                    }
                }
                catch { }
            }
            else if (f.Opcode == WorldOpcodes.ZoneSkillHitEffectNotifyS2C)
            {
                try
                {
                    var hit = ZoneSkillHitEffectNotify.Parser.ParseFrom(f.Payload);
                    if (hit.TargetEntityId != 0) combatEntities.Add(hit.TargetEntityId);
                    if (hit.AttackerEntityId != 0) combatEntities.Add(hit.AttackerEntityId);
                }
                catch { }
            }
        }

        var records = new List<object>(spawnsByEntity.Count);
        int hostileCount = 0;
        int friendlyCount = 0;
        int hostileWithWaypoints = 0;
        int friendlyWithWaypoints = 0;
        var hostileFactions = new Dictionary<int, int>();
        var friendlyFactions = new Dictionary<int, int>();

        foreach (var kv in spawnsByEntity.OrderBy(k => k.Key))
        {
            ulong eid = kv.Key;
            var s = kv.Value;
            int catalogId = s.WireNpcId >> 1;
            NpcTemplateEntity? tmpl = null;
            if (!catalog.Npcs.TryGetValue(catalogId, out tmpl))
            {
                catalog.Npcs.TryGetValue(s.WireNpcId, out tmpl);
            }

            // Distinguish true hostile monsters from friendly NPCs & non-aggressive training dummies (MaxHp >= 1,000,000).
            bool isTrainingDummy = s.MaxHp >= 1_000_000;
            bool isHostile = !isTrainingDummy && ((tmpl?.IsHostile ?? false) || (tmpl is null && combatEntities.Contains(eid)));
            if (isHostile)
            {
                hostileCount++;
                hostileFactions[s.Faction22] = hostileFactions.GetValueOrDefault(s.Faction22) + 1;
            }
            else
            {
                friendlyCount++;
                friendlyFactions[s.Faction22] = friendlyFactions.GetValueOrDefault(s.Faction22) + 1;
            }

            int maxHp = s.MaxHp > 0 ? s.MaxHp : (tmpl?.MaxHp > 0 ? tmpl.MaxHp : 2600);
            int level = tmpl is { Level: > 0 } ? tmpl.Level : (s.Level > 0 ? s.Level : 1);

            var wpList = new List<object>();
            float estimatedRunSpeed = 400.0f;
            if (waypointsByEntity.TryGetValue(eid, out var rawWps) && rawWps.Count > 0)
            {
                float lastX = s.X, lastY = s.Y, lastZ = s.Z;
                double lastTs = rawWps[0].TsMs;
                wpList.Add(new { pos_x = MathF.Round(s.X, 2), pos_y = MathF.Round(s.Y, 2), pos_z = MathF.Round(s.Z, 2) });
                var speeds = new List<float>();
                foreach (var w in rawWps)
                {
                    if (wpList.Count >= 32) break;
                    float dx = w.X - lastX;
                    float dy = w.Y - lastY;
                    float dist = MathF.Sqrt((dx * dx) + (dy * dy));
                    double dtSec = (w.TsMs - lastTs) / 1000.0;
                    if (dist >= 120.0f && dist <= 1800.0f)
                    {
                        if (dtSec is >= 0.08 and <= 4.0)
                        {
                            float spd = (float)(dist / dtSec);
                            if (spd is >= 120.0f and <= 750.0f) speeds.Add(spd);
                        }
                        wpList.Add(new { pos_x = MathF.Round(w.X, 2), pos_y = MathF.Round(w.Y, 2), pos_z = MathF.Round(w.Z, 2) });
                        lastX = w.X; lastY = w.Y; lastZ = w.Z; lastTs = w.TsMs;
                    }
                }
                if (speeds.Count > 0)
                {
                    speeds.Sort();
                    estimatedRunSpeed = MathF.Round(speeds[speeds.Count / 2], 1);
                }
                if (wpList.Count >= 2)
                {
                    if (isHostile) hostileWithWaypoints++; else friendlyWithWaypoints++;
                }
            }

            float walkSpeed = MathF.Round(Math.Clamp(estimatedRunSpeed * 0.55f, 160.0f, 260.0f), 1);
            records.Add(new
            {
                entity_id = eid,
                npc_id = s.WireNpcId,
                zone_id = s.ZoneId,
                pos_x = MathF.Round(s.X, 2),
                pos_y = MathF.Round(s.Y, 2),
                pos_z = MathF.Round(s.Z, 2),
                yaw = s.Yaw,
                max_hp = maxHp,
                level,
                is_hostile = isHostile,
                walk_speed = walkSpeed,
                run_speed = estimatedRunSpeed,
                patrol_waypoints = wpList
            });
        }

        string? outDir = Path.GetDirectoryName(outJsonPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        var payload = new
        {
            table = "world_npcs_kastleton",
            schema_version = 1,
            source = Path.GetFileName(pcapPath),
            count = records.Count,
            records
        };
        File.WriteAllText(outJsonPath, System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Extracted {records.Count} unique NPCs/monsters from {Path.GetFileName(pcapPath)} (Hostile={hostileCount} [WithPatrol={hostileWithWaypoints}], Friendly={friendlyCount} [WithPatrol={friendlyWithWaypoints}]) -> {outJsonPath}");
        Console.WriteLine($"  Hostile UnknownField22 counts : {string.Join(", ", hostileFactions.OrderByDescending(k => k.Value).Select(k => $"{k.Key}={k.Value}"))}");
        Console.WriteLine($"  Friendly UnknownField22 counts: {string.Join(", ", friendlyFactions.OrderByDescending(k => k.Value).Select(k => $"{k.Key}={k.Value}"))}");
        foreach (var grp in spawnsByEntity.Values.GroupBy(v => v.ZoneId))
        {
            Console.WriteLine($"  Zone {grp.Key}: {grp.Count()} spawns, {grp.Select(x => x.WireNpcId).Distinct().Count()} unique templates");
        }
    }

    private static void DumpInteractionsFromPcap(string pcapPath)
    {
        IReadOnlyList<CapturedWorldFrame> frames = PcapNgWorldStreamReader.ReadPort11000Frames(pcapPath);
        Console.WriteLine($"Total frames in {Path.GetFileName(pcapPath)}: {frames.Count}");

        // 0. List all C2S opcodes & counts
        Console.WriteLine("=== C2S Opcodes Summary ===");
        foreach (var grp in frames.Where(f => f.Direction == PacketDirection.C2S).GroupBy(f => f.Opcode).OrderByDescending(g => g.Count()))
        {
            Console.WriteLine($"  C2S 0x{grp.Key:X8}: {grp.Count(),5} frames (sizes: {string.Join(",", grp.Select(x => x.Payload.Length).Distinct().Order().Take(6))})");
        }

        // 1. Decode all unique S2C 0x12346F77 props
        Console.WriteLine("=== Unique S2C 0x12346F77 Props ===");
        var uniqueProps = new Dictionary<ulong, (int Seq, ulong TemplateId, float X, float Y, float Z, string State, byte[] Payload)>();
        foreach (var f in frames)
        {
            if (f.Direction != PacketDirection.S2C || f.Opcode != 0x12346F77u) continue;
            ulong eid = 0, tid = 0;
            float x = 0, y = 0, z = 0;
            string state = "";
            try
            {
                var cis = new CodedInputStream(f.Payload);
                uint tag;
                while ((tag = cis.ReadTag()) != 0)
                {
                    int fn = WireFormat.GetTagFieldNumber(tag);
                    var wt = WireFormat.GetTagWireType(tag);
                    if (fn == 4 && wt == WireFormat.WireType.Varint) eid = cis.ReadUInt64();
                    else if (fn == 5 && wt == WireFormat.WireType.Varint) tid = cis.ReadUInt64();
                    else if (fn == 11 && wt == WireFormat.WireType.LengthDelimited)
                    {
                        byte[] sub = cis.ReadBytes().ToByteArray();
                        var s1 = new CodedInputStream(sub);
                        uint t1;
                        while ((t1 = s1.ReadTag()) != 0)
                        {
                            if (WireFormat.GetTagFieldNumber(t1) == 1 && WireFormat.GetTagWireType(t1) == WireFormat.WireType.LengthDelimited)
                            {
                                byte[] posBytes = s1.ReadBytes().ToByteArray();
                                var s2 = new CodedInputStream(posBytes);
                                uint t2;
                                while ((t2 = s2.ReadTag()) != 0)
                                {
                                    int pfn = WireFormat.GetTagFieldNumber(t2);
                                    if (pfn == 1) x = s2.ReadFloat();
                                    else if (pfn == 2) y = s2.ReadFloat();
                                    else if (pfn == 3) z = s2.ReadFloat();
                                    else s2.SkipLastField();
                                }
                            }
                            else s1.SkipLastField();
                        }
                    }
                    else if (fn == 15 && wt == WireFormat.WireType.LengthDelimited) state = cis.ReadString();
                    else cis.SkipLastField();
                }
            }
            catch { }

            if (eid != 0 && !uniqueProps.ContainsKey(eid))
            {
                uniqueProps[eid] = (f.SequenceIndex, tid, x, y, z, state, f.Payload);
            }
        }

        Console.WriteLine($"Total unique 0x12346F77 props: {uniqueProps.Count}");
        foreach (var kv in uniqueProps.OrderBy(k => k.Value.State).ThenBy(k => k.Key))
        {
            var p = kv.Value;
            bool isTele = p.State.Contains("Waypoint", StringComparison.OrdinalIgnoreCase) ||
                          p.State.Contains("Portal", StringComparison.OrdinalIgnoreCase) ||
                          p.State.Contains("ShiftGear", StringComparison.OrdinalIgnoreCase) ||
                          p.State.Contains("Tele", StringComparison.OrdinalIgnoreCase) ||
                          p.State.Contains("Warp", StringComparison.OrdinalIgnoreCase) ||
                          p.State.Contains("RegionStone", StringComparison.OrdinalIgnoreCase) ||
                          p.State.Contains("Jump", StringComparison.OrdinalIgnoreCase) ||
                          p.State.Contains("Hook", StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"  {(isTele ? "[TELE]" : "      ")} Prop={kv.Key,-8} Tpl={p.TemplateId,-10} Pos=({p.X,9:F1},{p.Y,9:F1},{p.Z,8:F1}) State='{p.State}' Len={p.Payload.Length}B [{p.Seq}]");
            if (isTele)
            {
                Console.WriteLine($"         HEX: {Convert.ToHexString(p.Payload)}");
            }
        }

        // 2. Print all S2C 0x12347179 / 0x1234717B / 0x1234717D / 0x12347A31 / 0x12344444 frames
        Console.WriteLine("=== All S2C Interact / Grapple / Warp Frames ===");
        foreach (var f in frames)
        {
            if (f.Opcode is 0x12347178u or 0x12347179u or 0x1234717Au or 0x1234717Bu or 0x1234717Cu or 0x1234717Du or
                0x12347A30u or 0x12347A31u or 0x12344443u or 0x12344444u)
            {
                string hex = Convert.ToHexString(f.Payload.AsSpan(0, Math.Min(64, f.Payload.Length)));
                string ascii = new string(f.Payload.Select(b => b >= 32 && b < 127 ? (char)b : '.').ToArray());
                Console.WriteLine($"  [{f.SequenceIndex,5}] {f.Direction,-3} 0x{f.Opcode:X8} ({f.Payload.Length,3}B) {hex} | {ascii}");
            }
        }
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "LibertyCore.sln")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        return Directory.GetCurrentDirectory();
    }
}
