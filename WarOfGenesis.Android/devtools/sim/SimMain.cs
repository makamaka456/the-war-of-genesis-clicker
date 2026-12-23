// 헤드리스 시험기 — 안드로이드 APK 와 같은 소스(원본 duel-dx · WarOfGenesis.Assets + Platform 대용품)를 리눅스에서 돌린다.
// 안드로이드 자리(Droid/)만 아래로 바꾼다: 글자 · 그림 = PIL 도우미(pilserver.py), 소리 = 재생 시간만큼 기다리는 가짜, 화면 = PNG.
// 쓰기:  dotnet sim.dll <설정 파일(setup.txt)> <결과 폴더> <대본 파일>
// 대본(한 줄에 하나): wait 초 · shot 이름 · click x y · rclick x y · drag x1 y1 x2 y2 · key 이름|16진 · char 글 · wheel 칸 x y
//                   hold x y · release · twheel 칸 x y · bg · fg · monkey 초 [씨앗] (마구 누르기) · menu 명령번호 · pad 단추 초 · until 초 글(상태 줄에 그 글이 보일 때까지) · # 주석
#nullable enable
using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuelDx;
using DuelDx.Native;
using WarOfGenesis.Assets;
using WarOfGenesis.Droid.Game;

internal static class SimMain
{
    private static uint[] _last = [];
    private static int _lastW, _lastH;
    private static readonly object Gate = new();
    private static string _out = "";

    private static int Main(string[] args)
    {
        if (args.Length < 3) { Console.Error.WriteLine("쓰기: sim.dll <setup.txt> <결과 폴더> <대본>"); return 2; }
        _out = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(_out);
        string script = File.ReadAllText(args[2]);
        int w = int.TryParse(Environment.GetEnvironmentVariable("SIM_SCREEN_W"), out var sw) ? sw : 1280;
        int h = int.TryParse(Environment.GetEnvironmentVariable("SIM_SCREEN_H"), out var sh) ? sh : 960;
        PlatformHost.ScreenW = w;
        PlatformHost.ScreenH = h;
        TextEngine.Current = new PilText();
        TextEngine.Decoder = PilText.Decode;
        AudioSink.Open = (rate, ch) => { PacedSink.Opened++; return new PacedSink(rate, ch); };
        PlatformHost.Presenter = (px, pw, ph) =>
        {
            lock (Gate)
            {
                if (_last.Length != px.Length) _last = new uint[px.Length];
                px.AsSpan().CopyTo(_last);
                (_lastW, _lastH) = (pw, ph);
            }
        };
        PlatformHost.Dialog = (text, caption, buttons) => { Log($"대화 상자 [{caption}] {text.Replace('\n', ' ')} → {buttons.FirstOrDefault()}"); return 0; };

        Exception? crash = null;
        var game = new Thread(() =>
        {
            try
            {
                GameSetup.StorePath = Path.GetFullPath(args[0]);
                GameSetup.Load();
                GameSetup.Apply();
                OriginalGameSetup.Progress = (t, d, n) => { if (n == 0 || d == n || d % 500 == 0) Log($"{t} {d}/{n}"); };
                if (!OriginalGameSetup.Ensure()) throw new DirectoryNotFoundException("원본 게임 폴더를 모릅니다");
                CustomSprites.InstallExamples();
                Log("게임 시작");
                using var window = new GameWindow();
                window.Run();
                Log("게임 끝");
            }
            catch (Exception ex) { crash = ex; Log("터짐: " + ex); }
        }, 16 * 1024 * 1024) { IsBackground = true, Name = "Game" };
        var clock = Stopwatch.StartNew();
        game.Start();

        try { RunScript(script, game, () => crash); }
        catch (Exception ex) { Log("대본 오류: " + ex.Message); crash ??= ex; }
        PlatformHost.Post(Win32.WM_QUIT, 0, 0);
        game.Join(5000);
        Log($"끝 — {clock.Elapsed.TotalSeconds:F0}초, 틀 {PlatformHost.Frames}");
        return crash == null ? 0 : 1;
    }

    /// <summary>
    /// 기술 전수 — 지금 전투에서 work 자료 [from, to) 를 하나씩 세 가지로 써 본다: 0 가까운 적에게 · 1 맵 구석에서 LP 1 인 적에게 · 2 빈 칸에(대상 없음).
    /// 차례 진행을 가로채 기술 루틴만 돌린다. 게임 시계로 90초가 넘게 안 끝나면 「안끝남」, 예외는 「예외」 로 적고 다음으로 간다.
    /// </summary>
    private static void Works(int from, int to, double limit, Thread game)
    {
        int[] ids = [];
        using var ran1 = new ManualResetEventSlim();
        void OnGame(Action a) { ran1.Reset(); PlatformHost.RunOnGame(() => { try { a(); } finally { ran1.Set(); } }); ran1.Wait(5000); }
        OnGame(() => { var g = GameWindow._active!; g.Btl._events = []; g.Btl._eventFired = []; ids = [.. g._db!.Works.Keys.Where(k => k >= from && k < to).Order()]; });
        var home = new List<(UnitState U, int C, int R)>();
        int i = 0, variant = 0, ran = 0, bad = 0; double began = 0; bool done = false; object? mine = null;
        var end = DateTime.UtcNow.AddSeconds(limit);
        void Step()
        {
            var g = GameWindow._active!; var b = g.Btl;
            if (g._loading || g._units.Length == 0) return;
            if (home.Count == 0) home.AddRange(g._units.Where(u => u.Alive && u.OnField && u.Data != null).Select(u => (u, u.Col, u.Row)));
            b._outcome = "";   // 다 쓰러뜨려도 전투를 떠나지 않는다
            if (g.FieldOpen || g.Mos._mosesOpen || !g._battleLoaded) { done = true; Log($"전투를 떠났다 — work {(i < ids.Length ? ids[i] : 0)} 방식 {variant}"); return; }
            if (mine != null && ReferenceEquals(b._routine, mine))
            {
                if (g._lastTime - began < 90) return;
                Log($"안끝남 work {ids[i]} 방식 {variant} — 고르기 {b.Part1PickPending} 레벨업 {b.LevelUpOpen} 대사 {g.Tlk._talk != null} 사건 {b.EventsBusy} 바쁨 [{string.Join(",", g._units.Where(u => u.IsBusy).Select(u => $"{u.ChrCode}:{u.Action}/{u.Path.Count}"))}]"); bad++;
            }
            if (mine != null && ++variant > 2) { variant = 0; i++; }
            mine = null;
            if (i >= ids.Length) { done = true; return; }
            foreach (var (u, c, r) in home) { u.Alive = true; u.OnField = true; u.Path.Clear(); u.ResetTo(c, r); u.Hp = u.MaxHp; (u.Soul, u.Tp) = (u.MaxSoul, u.MaxTp); }
            (b._outcome, b._runningEvent) = ("", -1); b._levelUpQueue.Clear(); b._levelUpUnit = -1; g.Part1.LevelPicks.Clear();
            int caster = Array.FindIndex(g._units, u => u.Alive && u.OnField && u.IsAlly && u.Data != null);
            int foe = Array.FindIndex(g._units, u => u.Alive && u.OnField && !u.IsAlly && u.Data != null);
            if (caster < 0 || foe < 0) { done = true; Log("쓸 사람이 없다"); return; }
            var w = g._db!.Works[ids[i]]; var (a, f) = (g._units[caster], g._units[foe]);
            if (variant == 1) { f.WarpTo(0, 0); a.WarpTo(1, 1); foreach (var u in g._units.Where(u => !u.IsAlly)) u.Hp = Math.Min(u.Hp, 1); }
            else { int c = Math.Min(f.Col + 2, g.Cols - 1); a.WarpTo(c == f.Col ? f.Col - 1 : c, f.Row); }
            (b._turn, g._selected) = (caster, caster);
            var (tc, tr) = w.SelfCentred ? (a.Col, a.Row) : variant == 2 ? (Math.Min(a.Col + 1, g.Cols - 1), a.Row) : (f.Col, f.Row);
            began = g._lastTime; ran++;
            try { b._routine = b.UseWorkRoutine(caster, w, w.SelfCentred || variant == 2 ? -1 : foe, tc, tr, []); mine = b._routine; }
            catch (Exception ex) { bad++; Log($"예외(시작) work {w.Id} 방식 {variant}: {ex}"); if (++variant > 2) { variant = 0; i++; } }
        }
        while (!done && game.IsAlive && DateTime.UtcNow < end)
        {
            OnGame(Step);
            if (GameWindow._active?.Tlk._talk != null) { PlatformHost.Key(Win32.VK_RETURN, true); PlatformHost.Key(Win32.VK_RETURN, false); }   // 싸우며 하는 말은 넘긴다
        }
        Log($"기술 전수 — 자료 {ids.Length}개 중 {i}개, {ran}번 씀, 이상 {bad}{(done ? "" : " (시간이 다 됐다)")}{(game.IsAlive ? "" : $" — 게임이 죽었다: work {(i < ids.Length ? ids[i] : 0)} 방식 {variant}")}");
    }

    /// <summary>장면(필드) 전수 — part 의 필드 [from, to) 를 하나씩 열어 끝까지 간다(DUELDX_TESTSKIP=1 과 같이). 게임 시계 1800초가 넘으면 「안끝남」.</summary>
    private static readonly double FieldLimit = double.TryParse(Environment.GetEnvironmentVariable("SIM_FIELDSEC"), out double fl) ? fl : 1800;
    private static void Fields(int part, int from, int to, double limit, Thread game)
    {
        using var ran1 = new ManualResetEventSlim();
        void OnGame(Action a) { ran1.Reset(); PlatformHost.RunOnGame(() => { try { a(); } finally { ran1.Set(); } }); ran1.Wait(5000); }
        int id = from - 1, opened = 0, bad = 0; double began = 0; bool busy = false, done = false, ended = false;
        var end = DateTime.UtcNow.AddSeconds(limit);
        void Step()
        {
            var g = GameWindow._active!;
            if (g._loading || g.SceneFading || g._afterFadeOut != null) { if (!busy || g._lastTime - began < 1800) return; }
            if (part == 2 && g.Fld._fieldChoices is { Count: > 0 } picks) { g.Fld.ScriptVars[g.Fld._fieldChoiceVar] = (byte)Random.Shared.Next(1, picks.Count + 1); g.Fld._fieldChoices = null; }   // 고르기는 아무거나
            if (busy)
            {
                if (part == 1 ? !ended && g.TitleScr._titleOpen && g.Part1TitleScr.Field._open : g.FieldOpen)   // 502(전투) · 506(챕터 끝)은 onEnd 를 안 부르고 떠난다
                {
                    if (g._lastTime - began < FieldLimit) return;
                    Log($"안끝남 파트{part} 필드 {id} — 대사 {(part == 1 ? g.Part1TitleScr.Field.Script.Talk?.Text : g.Tlk._talk != null ? "있음" : null)} 고르기 {(part == 1 ? g.Part1TitleScr.Field.Script.Choice != null : g.Fld._fieldChoices != null)}"); bad++;
                    if (part == 2) { var f = g.Fld; Log($"   사건 {f._fieldEvent}@{f._fieldPc} 기다림 {f._fieldWaitUntil - g._lastTime:F1} 채널 {f._fieldWaitChannel} 돌아갈 {f._fieldReturn.Count} 곁 [{string.Join(" ", f._sideEvents.Select(e => $"{e.Event}@{e.Pc}"))}] 슬롯 {f._fieldSlots.Count(x => x.Alive())} 다음전투 {g.SceneFading}");
                        foreach (var e in f._field?.Events ?? []) if (e.Index != 0) Log($"     {(e.Index < f._fieldFired.Length ? f._fieldFired[e.Index] : -1)}/{e.MaxFire} 사건 {e.Index} 조건 {string.Join(" ", e.Conditions.Select(c => $"{c.Code}({string.Join(",", c.Args)})"))} 끝 {string.Join(" ", e.Actions.TakeLast(4).Select(c => $"{c.Code}({string.Join(",", c.Args)})"))}"); }
                }
                busy = false;
            }
            while (++id < to)
            {
                bool ok;
                if (part == 1) { ok = Part1Field.Load(id) != null; if (ok) { ended = false; g.Sys._confirm = null; g.TitleScr._titleOpen = true; g.Part1TitleScr.Open(); g.Part1TitleScr.Chapter._open = g.Part1TitleScr.Town._open = g.Part1TitleScr.Timeline._open = false; g.Part1TitleScr.Field.Open(id, () => ended = true); } }
                else { g.TitleScr._titleOpen = g.EpisodesScr._episodesOpen = g.Mos._mosesOpen = g.RecordsScr._recordsOpen = false; ok = g.Fld.OpenField(id); }   // 앞 장면이 연 화면이 남아 있으면 필드가 안 돈다
                if (ok) { opened++; busy = true; began = g._lastTime; return; }
            }
            done = true;
        }
        while (!done && game.IsAlive && DateTime.UtcNow < end) { OnGame(Step); PlatformHost.Key(Win32.VK_RETURN, true); PlatformHost.Key(Win32.VK_RETURN, false); Thread.Sleep(5); }   // 대사는 Enter 로 넘기고 고르기는 첫 줄
        Log($"필드 전수 — 파트{part} {from}~{id - 1}, {opened}개 엶, 이상 {bad}{(done ? "" : " (시간이 다 됐다)")}{(game.IsAlive ? "" : $" — 게임이 죽었다: 필드 {id}")}");
    }

    /// <summary>
    /// 파트2 이야기 자동 진행 — 새 게임 → 연대표에서 열린 에피소드 → 챕터의 장소(전투 · 장면) → 챕터 끝 → 연대표 … 를 스스로 돈다.
    /// 전투는 적을 쓰러뜨려 이긴다(사건은 돈다). 안 끝나는 전투 · 갈 곳 없는 챕터는 적고 건너뛴다.
    /// </summary>
    private static void Story2(double limit, int from, Thread game)
    {
        using var ran1 = new ManualResetEventSlim();
        void OnGame(Action a) { ran1.Reset(); PlatformHost.RunOnGame(() => { try { a(); } catch (Exception ex) { Log("로봇 예외: " + ex); } finally { ran1.Set(); } }); ran1.Wait(5000); }
        var end = DateTime.UtcNow.AddSeconds(limit);
        bool started = false, done = false; string at = ""; double since = 0; int killed = 0, stuck = 0, battles = 0, fields = 0, chapters = 0, idle = 0, lastPlace = -1, overs = 0, lastBattle = 0; var lost = new HashSet<int>(); double nextAt = 0;
        void Step()
        {
            var g = GameWindow._active!;
            if (g.Cut.Playing) return;                       // 영상은 아래 Enter 로 넘긴다
            if (g._loading || g.SceneFading || g._afterFadeOut != null) return;
            if (!started) { started = true; g.TitleScr.RunTitleButton(0); Log("파트2 이야기 — 새 게임"); return; }
            g.Sys._confirm = null;
            if (g.Fld._fieldChoices is { Count: > 0 } picks) { g.Fld.ScriptVars[g.Fld._fieldChoiceVar] = (byte)Random.Shared.Next(1, picks.Count + 1); g.Fld._fieldChoices = null; return; }
            bool moses = g.Mos._mosesOpen, field = g.FieldOpen, epi = g.EpisodesScr._episodesOpen;
            string now = epi ? "연대표" : field ? $"장면 {g.Fld._field?.Id}" : moses ? $"챕터 {g.Mos._mosesChp?.Id}" : g.TitleScr._titleOpen ? "타이틀" : $"전투 {g._scene.Id}";
            if (now != at)
            {
                if (!epi && !moses && !g.TitleScr._titleOpen) { if (field) fields++; else battles++; }
                at = now; since = g._lastTime; killed = 0; GameWindow.TestRunTrace("story2 " + now + (moses ? " 갈 곳 " + Places(g).Count : ""));
            }
            double stay = g._lastTime - since;
            if (g._lastTime < nextAt) return;
            nextAt = g._lastTime + 0.5;
            if (epi)
            {
                var list = g.EpisodesScr.Episodes();
                if (from > 0)
                {
                    Log($"모두 {list.Count} 에피소드: {string.Join(" ", list.Select(e => $"{e.No}→{e.Chapter}[{string.Join(",", e.Locks.Where(f => f >= 0))}]"))}");
                    foreach (var e in list) { if (e.No < from) g.EpisodesScr._episodesPicked.Add(e.No); if (e.No <= from) foreach (int f in e.Locks) if (f >= 0) g.FlagSt._flags[f] = 1; }
                    from = 0;
                }
                int i = list.FindIndex(e => g.EpisodesScr.EpisodeOpen(e) && !g.EpisodesScr._episodesPicked.Contains(e.No));
                if (i < 0) { Log($"이야기 끝 — 열린 에피소드를 다 했다(고른 것 {string.Join(",", g.EpisodesScr._episodesPicked.Order())} / 모두 {list.Count})"); done = true; return; }
                g.EpisodesScr._episodeTop = list[i].No / 2;
                var (ox, oy) = g.Mos.MosesOrigin(); var (x, y) = g.EpisodesScr.EpisodeCell(list[i].No);
                g.EpisodesScr.OnEpisodesClick(ox + x + 20, oy + y + 20);
                g.EpisodesScr.OnEpisodesClick(ox + x + 20, oy + y + 20);
                chapters++; Log($"에피소드 {list[i].No} → 챕터 {list[i].Chapter} (게임 시계 {g._lastTime:F0}초)");
                return;
            }
            if (g.TitleScr._titleOpen)
            {
                // 고르기를 잘못해 게임 오버가 됐거나 전투에서 졌다 — 그 장소를 다시 간다(고르기는 아무거나라 다음에는 다를 수 있다).
                if (stay < 3) return;
                if (g.Mos._mosesChp?.Id == 58 && lastBattle == 0) { Log("엔딩을 다 보고 타이틀로 나왔다"); done = true; return; }   // 마지막 챕터 — 끝 영상 0057 뒤
                if (lastBattle > 0) { Log($"전투 {lastBattle} 에서 졌다 — 다음에는 적을 안 쓰러뜨리고 이긴 것으로 넘긴다"); lost.Add(lastBattle); lastBattle = 0; }
                Log($"타이틀로 나왔다(게임 오버) — 챕터 {g.Mos._mosesChp?.Id} 장소 {lastPlace} 를 다시 한다"); overs++;
                g.TitleScr._titleOpen = false;
                if (g.Mos._mosesChp is { } again) { g.Mos._placesUsed.Remove((again.Id, lastPlace)); g.Mos.OpenMoses(); } else g.EpisodesScr.OpenEpisodes();
                return;
            }
            if (field)
            {
                lastBattle = 0;
                if (stay > FieldLimit) { Log($"안끝남 장면 {g.Fld._field?.Id} 사건 {g.Fld._fieldEvent}@{g.Fld._fieldPc}"); stuck++; g.Fld.LeaveField(); }
                return;
            }
            if (moses)
            {
                lastBattle = 0;
                if (g.Sys.ChapterEventRunning) { idle = 0; if (stay > FieldLimit) { Log($"안끝남 {now} 사건 {g.Fld._fieldEvent}@{g.Fld._fieldPc}"); stuck++; Leave(g); } return; }
                if (g.Mos._mosesFade > 0 || g.Mos._mosesSystemSwitch != null) return;
                var places = Places(g);
                if (places.Count > 0) { idle = 0; at = ""; lastPlace = places[0].No; g.Mos.MosesEnterPlace(places[0].Value, places[0].No); return; }
                // 갈 곳이 없다 — 행성 방문 · 편지 읽기로 열리는 사건을 돌려 본다.
                if (g.Mos._mosesChp is not { } chp) return;
                if (idle < 3) { idle++; foreach (var p in chp.Planets) g.Mos._planetVisits.Add((chp.Id, p.No)); g.Mos.DeliverMail(); foreach (int m in g.Mos._mailbox) g.Mos._mailRead.Add(m); return; }
                if (idle++ < 40) { if (idle % 12 == 0) g.Mos.OpenMoses(); return; }
                Log($"막힘 {now} — 남은 장소 {string.Join(" ", chp.Places.Where(p => !g.Mos.PlaceUsed(p) && p.Kind != ChapterFile.PlaceKind.Shop && !g.Mos._autoPlacesDone.Contains((chp.Id, p.No))).Select(p => $"{p.No}:{p.Value}{(p.Auto != 0 ? "자동" : "")}[{string.Join(",", p.Conditions.Select(c => c.ToString()))}]"))}");
                stuck++; Leave(g);
                return;
            }
            // 전투
            var b = g.Btl;
            lastBattle = g._scene.Id;
            if (b._deployOpen) { b.FinishDeploy(); return; }
            if (b._outcome.Length > 0 || b._runningEvent >= 0 || g.Tlk._talk != null) { if (stay > 1200) { Log($"안끝남 {now} 결과 '{b._outcome}' 사건 {b._runningEvent}"); stuck++; b._outcome = "승리"; b.LeaveFinishedBattleNow(); since = g._lastTime; } return; }
            if (!lost.Contains(lastBattle) && stay > killed * 60 + 3 && killed < 12) { killed++; foreach (var u in g._units.Where(u => u.Side != 4 && !u.IsAlly && u.Alive && u.OnField).ToList()) b.KillUnit(u);
                // 칸에 닿아야 이기는 전투(조건 402) — 내 편을 한 사람씩 그 칸에 세워 본다.
                if (killed > 1 && b._events.SelectMany(e => e.Conditions).Where(c => c.Code == 402).ToList() is { Count: > 0 } goals && g._units.Where(u => u.Side == 4 && u.Alive && u.OnField).ToList() is { Count: > 0 } mine)
                {
                    var c = goals[killed / 2 % goals.Count]; mine[killed % mine.Count].WarpTo(Math.Min(c.Args[2], c.Args[4]), Math.Min(c.Args[3], c.Args[5]));
                }
                b.CheckOutcome(); }
            else if (stay > (lost.Contains(lastBattle) ? 3 : 750)) { Log($"안끝남 {now} — 적을 다 쓰러뜨려도 안 끝난다(차례 {b._turnNo}) → 이긴 것으로 나간다"); stuck++;
                foreach (var e in b._events.Where(e => e.Actions.Any(x => x.Code is 6 or 10 or 11 or 102))) Log($"     사건 {e.Index} 조건 {string.Join(" ", e.Conditions.Select(c => $"{c.Code}({string.Join(",", c.Args)})"))} → {string.Join(" ", e.Actions.Where(x => x.Code is 6 or 10 or 11 or 102 or 103).Select(c => $"{c.Code}({string.Join(",", c.Args)})"))}");
                foreach (var x in b._events.Where(e => e.Actions.Any(x => x.Code is 6 or 10 || x.Code == 11 && x.Args[0] != 3)).SelectMany(e => e.Actions).Where(x => x.Code == 102)) g.FlagSt._flags[x.Args[0]] = (byte)x.Args[1];   // 이긴 사건이 세웠을 깃발
                b.ScriptedDestinationOnWipe(); b._outcome = "승리"; b.LeaveFinishedBattleNow(); since = g._lastTime; }
        }
        void Leave(GameWindow g) { idle = 0; g.EpisodesScr._chapterDone = true; g.Mos.OpenMoses(); }
        static List<ChapterFile.Place> Places(GameWindow g) => g.Mos._mosesChp is not { } chp ? [] :
            [.. chp.Planets.SelectMany(p => p.Places).Select(chp.PlaceOf).OfType<ChapterFile.Place>().Where(p => p.Auto == 0 && !g.Mos.PlaceUsed(p) && g.FlagSt.PlaceOpen(p) && p.Kind != ChapterFile.PlaceKind.Shop)];
        while (!done && game.IsAlive && DateTime.UtcNow < end) { OnGame(() => { Step(); if (!GameWindow._active!.TitleScr._titleOpen && !GameWindow._active!.SceneFading) { PlatformHost.Key(Win32.VK_RETURN, true); PlatformHost.Key(Win32.VK_RETURN, false); } }); Thread.Sleep(5); }   // 타이틀에서 Enter 는 새 게임이라 안 누른다
        Log($"파트2 이야기 — 에피소드 {chapters} · 전투 {battles} · 장면 {fields} · 게임 오버 {overs} · 막힘 {stuck}{(done ? "" : $" (시간이 다 됐다, {at})")}{(game.IsAlive ? "" : " — 게임이 죽었다: " + at)}");
    }

    /// <summary>디스크가 차 있는 때의 세이브 — 옛 방식(File.WriteAllText)은 앞 세이브를 잃고 SafeFile 은 남기나. 거의 찬 작은 디스크 자리를 준다.</summary>
    private static void FullDisk(string dir)
    {
        foreach (bool safe in new[] { false, true })
        {
            string path = Path.Combine(dir, safe ? "new.json" : "old.json"), first = new('a', 60_000), second = new('b', 600_000), what = "성공";
            File.WriteAllText(path, first);
            try { if (safe) SafeFile.WriteAllText(path, second); else File.WriteAllText(path, second); } catch (IOException ex) { what = ex.GetType().Name; }
            Log($"찬 디스크 — {(safe ? "새 방식" : "옛 방식")}: 쓰기 {what}, 앞 세이브 {(!File.Exists(path) ? "통째로 사라짐" : File.ReadAllText(path) == first ? "그대로 남음" : $"망가짐({new FileInfo(path).Length} 바이트)")}");
            foreach (var f in Directory.GetFiles(dir)) File.Delete(f);
        }
    }

    /// <summary>
    /// 메모리 뒤지기 — 정리(GC) 뒤에 남은 것을 뿌리(정적 필드 · GameWindow 와 그 화면들의 필드)마다 재서 큰 차례로 적는다. 뿌리 차례로 처음 닿은 쪽 몫으로 친다.
    /// 반사로 훑어 느리다(수백 MB 면 몇 초). 오래 할수록 커지는 캐시를 찾는 데 쓴다.
    /// </summary>
    private static void Heap(int top)
    {
        using var done = new ManualResetEventSlim();
        PlatformHost.RunOnGame(() =>
        {
            try
            {
                GC.Collect(2, GCCollectionMode.Aggressive, true, true); GC.WaitForPendingFinalizers(); GC.Collect();
                Log($"메모리 — 관리 힙 {GC.GetTotalMemory(true) / 1048576} MB, 프로세스 {Process.GetCurrentProcess().WorkingSet64 / 1048576} MB, 게임 시계 {GameWindow._active?._lastTime:F0}초");
                const System.Reflection.BindingFlags All = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
                var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
                var fields = new Dictionary<Type, System.Reflection.FieldInfo[]>();
                System.Reflection.FieldInfo[] Fields(Type t)
                {
                    if (fields.TryGetValue(t, out var have)) return have;
                    var list = new List<System.Reflection.FieldInfo>();
                    for (var at = t; at != null && at != typeof(object); at = at.BaseType)
                        list.AddRange(at.GetFields(All).Where(f => !f.IsStatic && !f.FieldType.IsPrimitive && !f.FieldType.IsEnum && !f.FieldType.IsPointer && f.FieldType != typeof(string) && !f.FieldType.IsByRefLike));
                    return fields[t] = [.. list];
                }
                static bool Plain(Type t) => t.IsPrimitive || t.IsEnum || t.IsPointer || t.IsValueType && !t.IsGenericType && t.Namespace?.StartsWith("System") == true;
                long Size(object? root)
                {
                    if (root == null) return 0;
                    long sum = 0; var todo = new Stack<object>(); todo.Push(root);
                    while (todo.TryPop(out var o))
                    {
                        var t = o.GetType();
                        if (!t.IsValueType && !seen.Add(o)) continue;
                        if (o is string text) { sum += 2 * text.Length + 24; continue; }
                        if (o is Type or System.Reflection.MemberInfo or Thread or System.Reflection.Assembly) continue;
                        if (o is Array a)
                        {
                            var et = t.GetElementType()!;
                            if (et.IsPrimitive) { sum += Buffer.ByteLength(a) + 24; continue; }
                            sum += 24 + 8L * a.Length;
                            if (!Plain(et)) foreach (var x in a) if (x != null) todo.Push(x);
                            continue;
                        }
                        sum += 24;
                        foreach (var f in Fields(t)) if (!Plain(f.FieldType) && f.GetValue(o) is { } v) todo.Push(v);
                    }
                    return sum;
                }
                var rows = new List<(long, string)>();
                var g = GameWindow._active!;
                foreach (var f in Fields(typeof(GameWindow)).OrderBy(f => f.FieldType.Namespace == "DuelDx" ? 1 : 0))
                {
                    if (f.GetValue(g) is not { } v) continue;
                    seen.Add(g);
                    if (f.FieldType.Namespace == "DuelDx" && !f.FieldType.IsValueType) foreach (var sub in Fields(v.GetType())) { if (sub.GetValue(v) is { } sv && !ReferenceEquals(sv, g)) rows.Add((Size(sv), $"{f.Name}.{sub.Name}")); }
                    rows.Add((Size(v), f.Name));
                }
                foreach (var t in typeof(GameWindow).Assembly.GetTypes().Where(t => !t.ContainsGenericParameters))
                    foreach (var f in t.GetFields(All).Where(f => f.IsStatic && !f.IsLiteral && !f.FieldType.IsPrimitive && !f.FieldType.IsPointer))
                        try { if (f.GetValue(null) is { } v) rows.Add((Size(v), $"{t.Name}.{f.Name}(정적)")); } catch (Exception) { }
                foreach (var (size, name) in rows.OrderByDescending(r => r.Item1).Take(top)) Log($"   {size / 1048576.0,8:F1} MB  {name}");
                Log($"   {rows.Sum(r => r.Item1) / 1048576.0,8:F1} MB  모두");
            }
            catch (Exception ex) { Log("메모리 뒤지기 실패: " + ex); }
            finally { done.Set(); }
        });
        done.Wait(60000);
    }

    /// <summary>마구 누르기 — 씨앗이 같으면 같은 차례. 폰에서 할 수 있는 것(탭 · 길게 · 끌기 · 두 손가락)과 단축 단추 · 패드가 보내는 키를 섞는다. 터지면 마지막 30개를 적는다.</summary>
    private static void Monkey(double seconds, int seed, Thread game, Func<Exception?> crash)
    {
        var r = new Random(seed);
        int[] keys = [0x1B, 0x0D, 0x0D, 0x20, 0x25, 0x26, 0x27, 0x28, 0x09, 'E', 'R', 'Q', 'C', 'Z', 'X', 'F', 'T', 'P', 'M', 'G', 'H', 'J', 'W', 'A', 'S', 'D', '1', '2', '3', 0x21, 0x22, 0x23, 0x24];
        var last = new Queue<string>();
        var clock = Stopwatch.StartNew();
        int n = 0, x = 640, y = 480;
        while (clock.Elapsed.TotalSeconds < seconds && game.IsAlive && crash() == null)
        {
            if (r.Next(3) != 0) (x, y) = (r.Next(PlatformHost.ClientW), r.Next(PlatformHost.ClientH));   // 셋에 하나는 같은 자리(고른 뒤 누르기)
            int kind = r.Next(100), k = keys[r.Next(keys.Length)];
            string what;
            if (n % 25 == 24) { for (int i = 0; i < 2; i++) { PlatformHost.Key(0x1B, true); Thread.Sleep(20); PlatformHost.Key(0x1B, false); Thread.Sleep(60); } }   // 창에 갇히지 않게 가끔 나온다
            if (kind < 55) { what = $"탭 {x},{y}"; PlatformHost.Batch(() => { PlatformHost.Mouse(Win32.WM_MOUSEMOVE, x, y); PlatformHost.Mouse(Win32.WM_LBUTTONDOWN, x, y); PlatformHost.Mouse(Win32.WM_LBUTTONUP, x, y); PlatformHost.Mouse(Win32.WM_MOUSEMOVE, -1, -1); }); }
            else if (kind < 65) { what = $"길게 {x},{y}"; PlatformHost.TouchRightDown(x, y); Thread.Sleep(60); PlatformHost.TouchRightUp(); }
            else if (kind < 72) { what = $"끌기 {x},{y}"; Click(Win32.WM_LBUTTONDOWN, Win32.WM_MOUSEMOVE, x, y); int tx = r.Next(PlatformHost.ClientW), ty = r.Next(PlatformHost.ClientH); PlatformHost.Mouse(Win32.WM_MOUSEMOVE, tx, ty); Thread.Sleep(30); PlatformHost.Mouse(Win32.WM_LBUTTONUP, tx, ty); PlatformHost.Mouse(Win32.WM_MOUSEMOVE, -1, -1); }
            else if (kind < 76) { int d = r.Next(2) * 2 - 1; what = $"휠 {d} {x},{y}"; PlatformHost.TouchWheel(120 * d, x, y); }
            else { what = $"키 {k:X2}"; PlatformHost.Key(k, true); Thread.Sleep(20); PlatformHost.Key(k, false); }
            last.Enqueue($"{clock.Elapsed.TotalSeconds:F1}s {what}");
            if (last.Count > 30) last.Dequeue();
            n++;
            Thread.Sleep(r.Next(20, 160));
        }
        Log($"마구 누르기 {n}번 · 씨앗 {seed} · {clock.Elapsed.TotalSeconds:F0}초{(crash() != null ? " · 터짐, 마지막: " + string.Join(" | ", last) : game.IsAlive ? "" : " · 게임이 스스로 끝남")}");
    }

    private static void Log(string line) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {line}");

    private static void RunScript(string script, Thread game, Func<Exception?> crash)
    {
        foreach (string raw in script.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (crash() != null || !game.IsAlive) { Log("게임이 멈춰 대본을 그만둔다"); return; }
            string[] p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int I(int i) => int.Parse(p[i]);
            switch (p[0])
            {
                case "wait": Sleep(double.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture), game); break;
                case "shot": Shot(p[1]); break;
                case "click": Click(Win32.WM_LBUTTONDOWN, Win32.WM_LBUTTONUP, I(1), I(2)); break;
                case "rclick": Click(Win32.WM_RBUTTONDOWN, Win32.WM_RBUTTONUP, I(1), I(2)); break;
                case "drag":
                    PlatformHost.Mouse(Win32.WM_MOUSEMOVE, I(1), I(2));
                    PlatformHost.Mouse(Win32.WM_LBUTTONDOWN, I(1), I(2));
                    for (int k = 1; k <= 10; k++) { Thread.Sleep(30); PlatformHost.Mouse(Win32.WM_MOUSEMOVE, I(1) + (I(3) - I(1)) * k / 10, I(2) + (I(4) - I(2)) * k / 10); }
                    PlatformHost.Mouse(Win32.WM_LBUTTONUP, I(3), I(4));
                    break;
                case "move": PlatformHost.Mouse(Win32.WM_MOUSEMOVE, I(1), I(2)); break;
                case "key":
                {
                    int vk = Vk(p[1]);
                    PlatformHost.Key(vk, true); Thread.Sleep(60); PlatformHost.Key(vk, false);
                    break;
                }
                case "char": foreach (char c in line[5..]) PlatformHost.Char(c); break;
                case "wheel": PlatformHost.Wheel(120 * I(1), I(2), I(3)); break;
                case "twheel": PlatformHost.TouchWheel(120 * I(1), I(2), I(3)); break;   // 폰 두 손가락 위아래와 같게
                case "hold": PlatformHost.TouchRightDown(I(1), I(2)); break;   // 폰 길게 누르기(누르고 있기) — release 로 뗀다
                case "release": PlatformHost.TouchRightUp(); break;
                case "menu": PlatformHost.Command(I(1)); break;
                case "pad":
                {
                    ushort bit = (ushort)typeof(PadState).GetField(p[1])!.GetValue(null)!;
                    PadState.Connected = true;
                    PadState.Set(bit, true);
                    Sleep(double.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture), game);
                    PadState.Set(bit, false);
                    break;
                }
                case "nopad": PadState.Connected = false; break;
                case "menus": DumpMenu(Win32.MenuBar, ""); break;
                case "bgm":   // 배경음악 푸는 시간 — 파트2 곡(Bink 소리) · 파트1 곡(20000+n, 시디 곡은 WAV)
                    foreach (string arg in p.Skip(1))
                    {
                        int id = int.Parse(arg);
                        var sw = Stopwatch.StartNew();
                        PcmSound? pcm = id >= Part1Game.BgmBase ? Part1CdMusic.Music(id - Part1Game.BgmBase, m => Log("    " + m)) : BinkAudio.Open(VoicePack.BgmPath(id)).Decode();
                        Log($"곡 {id}: {(pcm == null ? "없음" : $"{pcm.Samples.Length / Math.Max(1, pcm.Channels) / (double)pcm.SampleRate:F0}초 길이")} — 푸는 데 {sw.Elapsed.TotalSeconds:F2}초");
                    }
                    break;
                case "mem":   // 메모리 — 프로세스 RSS · .NET 힙 · 정리(가장 센 GC) 뒤
                {
                    long Rss() => long.Parse(File.ReadAllLines("/proc/self/status").First(l => l.StartsWith("VmRSS")).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024;
                    var info = GC.GetGCMemoryInfo();
                    Log($"메모리: RSS {Rss()}MB · .NET 힙 {info.HeapSizeBytes >> 20}MB · 조각 {info.FragmentedBytes >> 20}MB");
                    if (GameWindow._active is { } g)
                        Log($"  글 그림 {g._textCache.Count}개 · 인물 그림 {g._sprites.Count}개 · 판 {g._fb.Length * 4 >> 20}MB");
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    info = GC.GetGCMemoryInfo();
                    Log($"  정리 뒤: RSS {Rss()}MB · .NET 힙 {info.HeapSizeBytes >> 20}MB");
                    break;
                }
                case "ending":
                    PlatformHost.RunOnGame(() =>
                    {
                        var file = Part1EndingMovie.Find();
                        Log($"엔딩 영상 찾기: {file ?? "없음"} · 모드 창 글: {string.Join(" / ", Part1EndingMovie.Status().Select(t => t.Text))}");
                        if (file != null) GameWindow._active?.Cut.StartVideo(() => Part1EndingMovie.Prepare(file), played => Log($"엔딩 영상 틀기: {played}"));
                    });
                    break;
                case "movie": { int n = I(1); PlatformHost.RunOnGame(() => Log($"영상 {n} 걸기: {GameWindow._active?.Cut.StartMovie(n)}")); break; }
                case "tap":   // 폰 터치 탭과 같게 — 옮기기 · 누르기 · 떼기 · 화면 밖으로를 한 묶음(Droid/Input.cs TouchMouse)
                {
                    int tx = I(1), ty = I(2);
                    PlatformHost.Batch(() =>
                    {
                        PlatformHost.Mouse(Win32.WM_MOUSEMOVE, tx, ty);
                        PlatformHost.Mouse(Win32.WM_LBUTTONDOWN, tx, ty);
                        PlatformHost.Mouse(Win32.WM_LBUTTONUP, tx, ty);
                        PlatformHost.Mouse(Win32.WM_MOUSEMOVE, -1, -1);
                    });
                    break;
                }
                case "cam": PlatformHost.RunOnGame(() => { var g = GameWindow._active!; Log($"카메라 x={g.Btl._camPosX:F0} y={g.Btl._camPos:F0} 마우스뷰={g.Btl._mouseView} 모드창={g.TuningScr._tuningOpen}"); }); break;
                case "audio": Log($"소리 장치로 나간 바이트: {PacedSink.BytesOut:N0} · 장치 연 수 {PacedSink.Opened} · 스레드 {Process.GetCurrentProcess().Threads.Count} · 게임 시계 {GameWindow._active?._lastTime:F1}초"); break;
                case "monkey": Monkey(double.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture), p.Length > 2 ? I(2) : 1, game, crash); break;   // 마구 누르기 초 [씨앗]
                case "works": Works(I(1), I(2), p.Length > 3 ? I(3) : 60, game); break;   // 기술 전수 from to [초]
                case "p1script":   // 파트1 사건 글 — chapter|battle|field 번호
                    IReadOnlyList<Part1BattleEvent>? evs = p[1] == "chapter" ? Part1Chapter.Load(I(2))?.Events : p[1] == "battle" ? Part1Battle.Load(I(2))?.Events : Part1Field.Load(I(2))?.Events;
                    foreach (var e in evs ?? []) Log($"[{line}] 사건 {e.Index} ×{e.MaxFire} 조건 {string.Join(" ", e.Conditions.Select(c => $"{c.Code}({string.Join(",", c.Args)})"))} → {string.Join(" ", e.Actions.Select(c => $"{c.Code}({string.Join(",", c.Args)})"))}");
                    break;
                case "stale":   // 부하가 막 치려는 순간에 전투가 바뀐 때 — 예약된 타격이 다음 전투(번호)로 넘어가나. 넘어가면 없는 번호를 때려 죽거나 엉뚱한 사람이 맞는다
                    PlatformHost.RunOnGame(() => { var g = GameWindow._active!; var b = g.Btl; var u = g._units.First(x => x.Alive); var w = g._db!.Works.Values.First(x => x.IsDamage);
                        b._followerHits.Add((g._lastTime + 0.5, u, w, [g._units.Length + 40], [])); b._part1HurtStrikeRunning = true; b._skillLeader = 0;
                        bool ok = g.Sys.StartBattle(I(1)); Log($"전투 {I(1)} 열기 {ok} — 넘어온 부하 타격 {b._followerHits.Count} · 둘레 타격 도는 중 {b._part1HurtStrikeRunning} · 치는 대장 {b._skillLeader}"); });
                    break;
                case "hitby":   // 사건 조건 301 만들기 — 때린이 맞은이 [1 = 쓰러뜨림]. 정해진 인물이 끝내야 이기는 전투를 시험할 때
                    PlatformHost.RunOnGame(() => { var g = GameWindow._active!; var b = g.Btl; var by = b.EventFighters(I(1)).First(x => x.Alive && x.OnField); var to = b.EventFighters(I(2)).First();
                        to.LastHitBy = by; if (p.Length > 3) b.KillUnit(to); b._eventCheckDue = 0xF; Log($"{by.ChrCode}(편 {by.Side}) 이 {to.ChrCode}(편 {to.Side}) 를 때림"); });
                    break;
                case "alone":   // 그 레코드의 편을 그 사람만 남기고, 다른 레코드를 곁에 세운다 — 남길이 다가갈이 (전투 0266)
                    PlatformHost.RunOnGame(() => { var g = GameWindow._active!; var b = g.Btl; var last = b.EventFighters(I(1)).First(); var near = b.EventFighters(I(2)).First();
                        foreach (var x in g._units.Where(x => x.Side == last.Side && x != last && x.Alive).ToList()) b.KillUnit(x);
                        near.WarpTo(last.Col, last.Row + 1); b._eventCheckDue = 0xF; Log($"편 {last.Side} 은 {last.ChrCode} 만 남기고 {near.ChrCode} 를 곁에 세움"); });
                    break;
                case "evs":   // 지금 전투의 판 크기 · 사건 글(파트2 도)
                    PlatformHost.RunOnGame(() => { var g = GameWindow._active!; Log($"전투 {g._scene.Id} 판 {g.Cols}×{g.Rows} 유닛 {g._units.Length}");
                        foreach (var e in g.Btl._events) Log($"  사건 {e.Index} ×{e.MaxFire} 조건 {string.Join(" ", e.Conditions.Select(c => $"{c.Code}({string.Join(",", c.Args)})"))} → {string.Join(" ", e.Actions.Select(c => $"{c.Code}({string.Join(",", c.Args)})"))}"); });
                    break;
                case "fields": Fields(I(1), I(2), I(3), p.Length > 4 ? I(4) : 60, game); break;   // 필드 전수 파트 from to [초]
                case "story2": Story2(double.Parse(p[1]), p.Length > 2 ? I(2) : 0, game); break;   // 파트2 이야기 자동 진행 초 [이 번호 에피소드부터 — 앞 에피소드의 잠금 깃발을 세워 두고]
                case "fulldisk": FullDisk(p[1]); break;
                case "memcap": MemoryCap.Percent = I(1); MemoryCap.KeepMs = I(2); break;   // 그림 · 음성 · 영상 저장소 한도 백분율 · 안 버리는 시간 ms
                case "heap": Heap(p.Length > 1 ? I(1) : 15); break;   // 무엇이 메모리를 쥐고 있나 [몇 줄]
                case "sfxcap": GameWindow.SfxLimit = (long)(double.Parse(p[1]) * 1048576); GameWindow.SfxKeepMs = p.Length > 2 ? I(2) : GameWindow.SfxKeepMs; break;   // 효과음을 쥐는 한도 MB [안 버리는 ms]
                case "bg": AudioSink.SetPaused(true); PlatformHost.Activate(false); break;    // 폰 홈 단추(OnPause) — fg 로 돌아온다(OnResume)
                case "fg": AudioSink.SetPaused(false); PlatformHost.Activate(true); break;
                case "files": foreach (var f in Directory.EnumerateFiles(Environment.GetEnvironmentVariable("DUELDX_SAVEDIR")!, p.Length > 1 ? p[1] : "*", SearchOption.TopDirectoryOnly)) Log("  " + Path.GetFileName(f) + " " + new FileInfo(f).Length); break;
                default: Log("모르는 줄: " + line); break;
            }
            Thread.Sleep(80);
        }
    }

    private static void DumpMenu(Win32.MenuNode? node, string indent)
    {
        if (node == null) { Log("메뉴 막대 없음"); return; }
        foreach (var item in node.Items.ToArray())
        {
            Log($"{indent}{(item.Separator ? "────" : item.Text)}{(item.Sub == null && !item.Separator ? $"  [{item.Id}]" : "")}{(item.Checked ? " ✓" : "")}");
            if (item.Sub != null) DumpMenu(item.Sub, indent + "    ");
        }
    }

    private static void Sleep(double seconds, Thread game)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until && game.IsAlive) Thread.Sleep(50);
    }

    private static void Click(uint down, uint up, int x, int y)
    {
        PlatformHost.Mouse(Win32.WM_MOUSEMOVE, x, y);
        Thread.Sleep(40);
        PlatformHost.Mouse(down, x, y);
        Thread.Sleep(60);
        PlatformHost.Mouse(up, x, y);
    }

    private static int Vk(string name) => name.ToUpperInvariant() switch
    {
        "ESC" => Win32.VK_ESCAPE, "ENTER" => Win32.VK_RETURN, "SPACE" => Win32.VK_SPACE,
        "LEFT" => Win32.VK_LEFT, "RIGHT" => Win32.VK_RIGHT, "UP" => Win32.VK_UP, "DOWN" => Win32.VK_DOWN,
        "TAB" => Win32.VK_TAB, "F12" => Win32.VK_F12, "F11" => Win32.VK_F11,
        var s when s.Length == 1 => s[0],
        var s when s.StartsWith("0X") => Convert.ToInt32(s, 16),
        var s => throw new ArgumentException("모르는 키 " + s),
    };

    private static void Shot(string name)
    {
        Thread.Sleep(100);
        uint[] px;
        int w, h;
        lock (Gate) { px = (uint[])_last.Clone(); (w, h) = (_lastW, _lastH); }
        if (w == 0) { Log($"shot {name}: 아직 그린 틀이 없다"); return; }
        for (int i = 0; i < px.Length; i++) px[i] |= 0xFF000000;
        using var file = File.Create(Path.Combine(_out, name + ".png"));
        Png.Write(file, px, w, h);
        Log($"shot {name} ({w}×{h}, 틀 {PlatformHost.Frames})");
    }
}

/// <summary>재생 시간만큼 기다리는 가짜 소리 장치 — 원본 믹서가 실제처럼 돈다.</summary>
internal sealed class PacedSink(int rate, int channels) : AudioSink
{
    public static long BytesOut;
    public static int Opened;
    private static readonly double Speed = double.TryParse(Environment.GetEnvironmentVariable("SIM_AUDIO_SPEED"), out double s) && s > 0 ? s : 1;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _due;
    public override void Write(byte[] data, int length)
    {
        Resting();
        Interlocked.Add(ref BytesOut, length);
        // 빨리 돌리는 시험(DUELDX_TESTRUN)은 소리도 같이 빨리 — 안 그러면 「곡이 끝날 때까지」 기다리는 장면이 멈춘 것처럼 보인다
        _due = Math.Max(_due, _clock.Elapsed.TotalSeconds - 0.1) + (double)length / (rate * channels * 2) / Speed;
        int ms = (int)((_due - _clock.Elapsed.TotalSeconds) * 1000);
        if (ms > 0) Thread.Sleep(ms);
    }
    public override void Flush() { }
    public override void Dispose() { }
}

/// <summary>글자 · 그림 — PIL 도우미(pilserver.py)에 맡긴다.</summary>
internal sealed class PilText : ITextEngine
{
    private static readonly object Gate = new();
    private static Process? _proc;
    private static readonly string Tmp = Path.Combine(Path.GetTempPath(), $"sim-pil-{Environment.ProcessId}.raw");

    private static JsonNode Ask(object req)
    {
        lock (Gate)
        {
            if (_proc == null)
            {
                string script = Path.Combine(AppContext.BaseDirectory, "pilserver.py");
                _proc = Process.Start(new ProcessStartInfo("python3", ["-I", script]) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false })!;
            }
            _proc.StandardInput.WriteLine(JsonSerializer.Serialize(req));
            _proc.StandardInput.Flush();
            var res = JsonNode.Parse(_proc.StandardOutput.ReadLine()!)!;
            if (res["error"] is { } err) throw new ArgumentException("PIL: " + err);
            return res;
        }
    }

    public bool HasFace(string face) => face is not ("가을체" or "Premi");

    public SizeF Measure(string text, Font font, bool typographic)
    {
        var r = Ask(new { op = "measure", text, size = font.Size, bold = font.Bold, file = font.FontFamily.File });
        float w = (float)r["w"]!.GetValue<double>(), h = (float)r["h"]!.GetValue<double>();
        return typographic ? new SizeF(w, h) : new SizeF(w + font.Size / 3, h);
    }

    public void Draw(uint[] pixels, int w, int h, string text, Font font, Color color, float x, float y)
    {
        lock (Gate)
        {
            File.WriteAllBytes(Tmp, ToRgba(pixels, w * h));
            Ask(new { op = "draw", text, size = font.Size, bold = font.Bold, file = font.FontFamily.File, w, h, x = x + font.Size / 6, y, argb = (uint)color.ToArgb(), @out = Tmp });
            FromRgba(File.ReadAllBytes(Tmp), pixels, w * h);
        }
    }

    public static (uint[] Px, int W, int H) Decode(Stream stream)
    {
        lock (Gate)
        {
            string src = Tmp + ".src";
            using (var f = File.Create(src)) stream.CopyTo(f);
            var r = Ask(new { op = "decode", path = src, @out = Tmp });
            int w = r["w"]!.GetValue<int>(), h = r["h"]!.GetValue<int>();
            var px = new uint[w * h];
            FromRgba(File.ReadAllBytes(Tmp), px, w * h);
            return (px, w, h);
        }
    }

    private static byte[] ToRgba(uint[] px, int n)
    {
        var b = new byte[n * 4];
        for (int i = 0; i < n; i++) { uint p = px[i]; b[i * 4] = (byte)(p >> 16); b[i * 4 + 1] = (byte)(p >> 8); b[i * 4 + 2] = (byte)p; b[i * 4 + 3] = (byte)(p >> 24); }
        return b;
    }

    private static void FromRgba(byte[] b, uint[] px, int n)
    {
        for (int i = 0; i < n; i++) px[i] = (uint)b[i * 4 + 3] << 24 | (uint)b[i * 4] << 16 | (uint)b[i * 4 + 1] << 8 | b[i * 4 + 2];
    }
}
