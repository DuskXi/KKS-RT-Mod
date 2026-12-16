// KKSR Host, WP9 9E (docs/standalone/控制反转规划.md 8.6 items 1 and 2, 2026-12-12): the cards' mod data read and deserialised on
// workers before the game asks.
//
// A card is 40 - 140 MB, nearly all of it one block: the plugins' data (ExtensibleSaveFormat's "KKEx": Material Editor's textures,
// overlays). ESF's hook on ChaFile.LoadFile reads the block (BinaryReader.ReadBytes), deserialises it (MessagePack) and raises the
// plugins' event. The first two are bytes in, objects out: they are done here, several cards at once, as soon as the bot says which
// cards come; the hook's two calls are answered with the result. Everything else of the hook and of LoadCharaFile stays the game's:
// the event and its subscribers run on the main thread, in their order, at their moment.
//
// Each result is handed out once (the plugins change the dictionary in place): a card shown twice is read twice. Answered only for
// the same file (path, length, time of change) and the same block (position, size) as the hook asks for; anything else, an error
// here included, takes the hook's own way. KKSR_CARD_AHEAD=1; KKSR_VERIFY=1: the own way as well, both serialised again and their
// bytes compared.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using BepInEx.Logging;
using HarmonyLib;

namespace KKSR.Host
{
    internal static class CardAhead
    {
        private sealed class Card
        {
            internal string Path;
            internal long Length, Pos, Size;
            internal DateTime Changed;
            internal object Data; // Dictionary<string, PluginData>
            internal int State;   // 0 waiting, 1 a worker has it, 2 done, 3 not told (its own way)
            internal readonly ManualResetEvent Done = new ManualResetEvent(false);
        }

        internal static bool On { get; private set; }
        private static bool _verify;
        private static ManualLogSource _log;
        private static readonly List<Card> Cards = new List<Card>(); // under its own lock
        private static Func<byte[], object> _deserialise, _header;
        private static MethodInfo _serialise;
        private static object _taken;
        private static int _hits, _own, _same, _other, _running;
        private static long _workTicks, _waitTicks;
        private const long MostBytes = 3L << 30; // not more held at once

        internal static void Install(ManualLogSource log)
        {
            _log = log;
            if (Environment.GetEnvironmentVariable("KKSR_CARD_AHEAD") != "1")
                return;
            _verify = Environment.GetEnvironmentVariable("KKSR_VERIFY") == "1";
            try
            {
                MethodInfo hook = AccessTools.Method(AccessTools.TypeByName("ExtensibleSaveFormat.ExtendedSave")?.GetNestedType("Hooks", AccessTools.all), "ChaFileLoadFileHook");
                if (hook == null)
                    throw new MissingMethodException("ExtendedSave.Hooks.ChaFileLoadFileHook");
                new Harmony("kksr.host.loader.cardahead").Patch(hook, transpiler: new HarmonyMethod(typeof(CardAhead), nameof(Answered)));
                if (_deserialise == null || _header == null)
                    throw new MissingMethodException("the hook's ReadBytes and Deserialize");
                On = true;
                log.LogInfo("KKSR Host: the cards' mod data deserialised on workers (KKSR_CARD_AHEAD=1" + (_verify ? ", verified" : "") + ")");
            }
            catch (Exception e)
            {
                log.LogWarning("KKSR Host: the cards' mod data stays the game's to read: " + e.Message);
            }
        }

        // the hook's own two calls, answered by Read and Take
        private static IEnumerable<CodeInstruction> Answered(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            int read = code.FindIndex(c => c.operand is MethodInfo m && m.Name == "ReadBytes" && m.DeclaringType == typeof(BinaryReader));
            int make = code.FindIndex(c => c.operand is MethodInfo m && m.Name == "Deserialize" && m.IsStatic && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(byte[]));
            if (read < 0 || make < read)
                return code;
            var own = (MethodInfo)code[make].operand;
            MethodInfo open = own.GetGenericMethodDefinition();
            _deserialise = (Func<byte[], object>)Delegate.CreateDelegate(typeof(Func<byte[], object>), own);
            _header = (Func<byte[], object>)Delegate.CreateDelegate(typeof(Func<byte[], object>), open.MakeGenericMethod(typeof(BlockHeader)));
            Type data = own.ReturnType;
            _serialise = own.DeclaringType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                            .First(m => m.Name == "Serialize" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.ReturnType == typeof(byte[])).MakeGenericMethod(data);
            code[read].opcode = OpCodes.Call;
            code[read].operand = AccessTools.Method(typeof(CardAhead), nameof(Read));
            code.Insert(make + 1, new CodeInstruction(OpCodes.Castclass, data));
            code[make].opcode = OpCodes.Call;
            code[make].operand = AccessTools.Method(typeof(CardAhead), nameof(Take));
            return code;
        }

        private static byte[] Read(BinaryReader reader, int size)
        {
            _taken = null;
            if (On && reader.BaseStream is FileStream file)
            {
                Card card = null;
                string path = Full(file.Name);
                lock (Cards)
                {
                    card = Cards.Where(c => c.Path == path && c.State != 3).OrderByDescending(c => c.State).FirstOrDefault();
                    if (card != null)
                    {
                        Cards.Remove(card);
                        if (card.State == 0) // not begun: done here and now, the workers go on with the next
                        {
                            card.State = 3;
                            card = null;
                        }
                    }
                }
                if (card != null)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    if (card.Done.WaitOne(20000) && card.State == 2 && card.Pos == reader.BaseStream.Position && card.Size == size && card.Length == file.Length &&
                        card.Changed == File.GetLastWriteTimeUtc(path))
                        _taken = card.Data;
                    _waitTicks += Stopwatch.GetTimestamp() - t0;
                }
            }
            if (_taken == null)
                _own++;
            else if (!_verify)
                return null; // what follows is Take: it needs no bytes
            return reader.ReadBytes(size);
        }

        private static object Take(byte[] bytes)
        {
            object taken = _taken;
            _taken = null;
            if (taken == null)
                return _deserialise(bytes);
            _hits++;
            if (_verify)
            {
                object own = _deserialise(bytes);
                var a = (byte[])_serialise.Invoke(null, new[] { taken });
                var b = (byte[])_serialise.Invoke(null, new[] { own });
                if (a.Length == b.Length && a.SequenceEqual(b))
                    _same++;
                else
                {
                    _other++;
                    _log.LogWarning("KKSR Host: card data read ahead differs from the game's own (" + a.Length + " / " + b.Length + " bytes)");
                }
                return own;
            }
            return taken;
        }

        private static string Full(string path) => Path.GetFullPath(path).ToLowerInvariant();

        internal static void Coming(string[] cards)
        {
            if (!On)
                return;
            lock (Cards)
            {
                foreach (Card old in Cards)
                    old.State = old.State == 0 ? 3 : old.State;
                Cards.Clear();
                long all = 0;
                foreach (string card in cards)
                {
                    var f = new FileInfo(card);
                    if (!f.Exists || (all += f.Length) > MostBytes)
                        continue;
                    Cards.Add(new Card { Path = Full(card), Length = f.Length, Changed = f.LastWriteTimeUtc });
                }
                int workers = Math.Min(Math.Min(4, Math.Max(1, Environment.ProcessorCount / 4)), Cards.Count);
                for (; _running < workers; _running++)
                    new Thread(Work) { IsBackground = true, Name = "KKSR cards" }.Start();
            }
        }

        private static void Work()
        {
            byte[] block = new byte[0]; // one a worker, for all its cards
            while (true)
            {
                Card card;
                lock (Cards)
                {
                    card = Cards.FirstOrDefault(c => c.State == 0);
                    if (card == null)
                    {
                        _running--;
                        return;
                    }
                    card.State = 1;
                }
                long t0 = Stopwatch.GetTimestamp();
                bool told = false;
                try
                {
                    told = Deserialise(card, ref block);
                }
                catch (Exception)
                {
                    // the game's own way says what is wrong with it
                }
                Interlocked.Add(ref _workTicks, Stopwatch.GetTimestamp() - t0);
                card.State = told ? 2 : 3;
                card.Done.Set();
            }
        }

        // the card's head as ChaFile.LoadFile(BinaryReader, bool, bool) reads it, to the mod data's block
        private static bool Deserialise(Card card, ref byte[] block)
        {
            using (var f = new FileStream(card.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
            using (var r = new BinaryReader(f))
            {
                long png = PngFile.GetPngSize(r);
                if (png > 0)
                    f.Seek(png, SeekOrigin.Current);
                if (f.Position >= f.Length || r.ReadInt32() > 100 || r.ReadString() != "【KoiKatuCharaSun】")
                    return false;
                r.ReadString();
                int face = r.ReadInt32();
                f.Seek(face, SeekOrigin.Current);
                var header = (BlockHeader)_header(r.ReadBytes(r.ReadInt32()));
                r.ReadInt64();
                BlockHeader.Info info = header.SearchInfo("KKEx");
                if (info == null || info.size <= 0 || info.size > int.MaxValue)
                    return false;
                card.Pos = f.Position + info.pos;
                card.Size = info.size;
                f.Position = card.Pos;
                int size = (int)info.size;
                if (block.Length < size)
                    block = new byte[size];
                for (int at = 0; at < size;)
                {
                    int n = f.Read(block, at, size - at);
                    if (n <= 0)
                        return false;
                    at += n;
                }
                card.Data = _deserialise(block);
                return card.Data != null;
            }
        }

        internal static string Line() => On
            ? "cards' mod data: " + _hits + " ready, " + _own + " read by the game" + (_verify ? ", " + _same + " proved the same, " + _other + " not" : "") + "; workers " +
              Ms(_workTicks) + " ms, waited for " + Ms(_waitTicks) + " ms"
            : null;

        private static string Ms(long ticks) => (ticks * 1000.0 / Stopwatch.Frequency).ToString("0");
    }
}
