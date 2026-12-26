using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Shaderless.Tests;

/// <summary>Runs the page's script under node with a stub document and reads what it renders.</summary>
[TestClass]
public class UiCardTests
{
    const string Harness = """
        const vm = require('vm'), fs = require('fs');
        const elements = {}, posted = [], confirms = [];
        const element = () => ({ innerHTML: '', innerText: '', textContent: '', value: '', style: {}, dataset: {}, checked: false,
          classList: { add() {}, remove() {}, toggle() {} }, addEventListener() {}, appendChild() {}, querySelector: () => element(),
          querySelectorAll: () => [], focus() {}, setAttribute() {}, removeAttribute() {} });
        const context = {
          console, setTimeout: () => 0, setInterval: () => 0, clearInterval() {}, clearTimeout() {}, navigator: {},
          alert() {}, confirm: text => { confirms.push(text); return true; },
          document: { getElementById: id => id.startsWith('game-') && id !== 'game-grid' ? null : (elements[id] ||= element()),
            querySelectorAll: () => [], querySelector: () => null, addEventListener() {}, createElement: element },
          window: { addEventListener() {}, external: { sendMessage: m => posted.push(JSON.parse(m)) } },
        };
        context.window.external.receiveMessage = () => {};
        vm.createContext(context);
        vm.runInContext(fs.readFileSync(process.argv[2], 'utf8'), context);

        const game = (id, extra) => ({ id, name: 'Game ' + id, source: 0, engine: 1, state: 1, totalShadersEstimated: 10, recordedPsos: 0,
          cacheSizeBytes: 1000, newRecordedPsos: 0, ...extra });
        const apply = (n, extra) => ({ compiledBytes: 5000, new: n, common: 3, onlyGame: 2, hasBackup: false, problem: null, ...extra });
        const send = m => context.onMessage(m);
        const render = (games, sessions = []) => {
          send({ type: 'state', games, offline: { appIds: [], launchOption: 'opt', sessions } });
          grids.push(elements['game-grid'].innerHTML);
          return { grid: elements['game-grid'].innerHTML, banner: elements['offline-banner'].innerHTML };
        };
        const out = {};
        const grids = [];
        out.fresh = render([game('1', { cacheApply: apply(7) })]).grid;
        out.applied = render([game('1', { cacheApply: apply(0, { hasBackup: true }) })]).grid;
        out.cleared = render([game('1', { state: 0, cacheApply: apply(0, { compiledBytes: 0, common: 0, onlyGame: 0 }) })]).grid;
        out.nvidia = render([game('1', {})]).grid;
        out.active = render([game('1', {})], [{ appId: '1', kind: 'active', reason: 'R', command: 'CMD' }]);
        out.pending = render([game('1', {})], [{ appId: '1', kind: 'pending', reason: 'R', command: 'CMD' }]);
        send({ type: 'offline', sessions: [] });
        out.gone = elements['offline-banner'].innerHTML + elements['game-grid'].innerHTML;
        send({ type: 'confirm-compile', gameId: '1', gameName: 'G', count: 300000, estimate: 'about 3 hours' });
        send({ type: 'cache-result', gameId: '1', action: 'cache-add', status: 'NeedsConfirmation', message: 'M' });
        const running = { isRunning: true };
        out.onlyGame = render([game('1', { cacheApply: apply(0) })]).grid;
        out.same = render([game('1', { cacheApply: apply(0, { onlyGame: 0 }) })]).grid;
        out.runningNothingNew = render([game('1', { cacheApply: apply(0), ...running })]).grid;
        out.runningNew = render([game('1', { cacheApply: apply(7), ...running })]).grid;
        // the pill's text on the card, and the one set when a compile finishes
        const pill = extra => /status-pill[^>]*>([^<]*)</.exec(render([game('1', extra)]).grid)[1].trim();
        const finished = extra => {
          render([game('1', extra)]);
          const parts = {};
          context.applyProgressToCard({ dataset: {}, querySelector: s => (parts[s] ||= element()) },
            { gameId: '1', isComplete: true, percentage: 100 });
          return parts['.status-pill'].innerText;
        };
        const labels = extra => [pill(extra), pill({ ...extra, newRecordedPsos: 4 }), pill({ ...extra, compileNote: 'N' }), finished(extra)].join('|');
        out.apartLabels = labels({ cacheApply: apply(0) });
        out.inPlaceLabels = labels({});
        // tooltips whose text depends on the card, and the other kinds of card buttons
        out.recorded = render([game('1', { recordedPsos: 5, cacheApply: apply(7, { onlyGame: 0 }) })]).grid;
        out.problem = render([game('1', { cacheApply: apply(0, { problem: 'P' }) })]).grid;
        out.nothingCommon = render([game('1', { cacheApply: apply(0, { common: 0 }) })]).grid;
        render([game('1', { state: 0, needsRecordingFirst: true })]);
        render([game('1', { state: 0, needsRecordingFirst: true, recorderInstalled: true })]);
        render([game('1', { antiCheat: 'EAC', recorderInstalled: false })]);
        render([game('1', { antiCheat: 'EAC', recordedPsos: 5, ...running })]);
        render([game('1', { cacheApply: apply(0) })]);
        context.clearGameCache('1', 'G');
        out.clearConfirm = confirms.pop();
        render([game('1', {})]);
        context.clearGameCache('1', 'G');
        out.clearInPlaceConfirm = confirms.pop();
        out.grids = grids.join('');
        out.posted = posted; out.confirms = confirms;
        console.log(JSON.stringify(out));
        """;

    [TestMethod]
    public void CardsAndBanner_FollowTheCacheAndSessionState()
    {
        string dir = Directory.CreateTempSubdirectory("shaderless-ui-").FullName;
        try
        {
            string page = Shaderless.App.UiAssets.GetHtml();
            string script = Regex.Match(page, "<script>(.*)</script>", RegexOptions.Singleline).Groups[1].Value;
            File.WriteAllText(Path.Combine(dir, "page.js"), script);
            File.WriteAllText(Path.Combine(dir, "harness.js"), Harness);
            var start = new ProcessStartInfo("node", [Path.Combine(dir, "harness.js"), Path.Combine(dir, "page.js")])
            {
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            Process process;
            try { process = Process.Start(start)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Inconclusive("node is not installed: the page wasn't checked"); return; }
            var error = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode, error.Result);

            using var json = System.Text.Json.JsonDocument.Parse(output);
            string Get(string name) => json.RootElement.GetProperty(name).GetString()!;
            string Part(string name, string part) => json.RootElement.GetProperty(name).GetProperty(part).GetString()!;

            StringAssert.Contains(Get("fresh"), "Compiled, not applied");
            StringAssert.Contains(Get("fresh"), "7 new, 3 already in the game&#39;s cache, 2 only in the game&#39;s");
            StringAssert.Contains(Get("fresh"), "Add to Game");
            StringAssert.Contains(Get("fresh"), ">Replace<");
            Assert.DoesNotContain(">Undo<", Get("fresh"));

            StringAssert.Contains(Get("applied"), "Nothing new: the game already has all of these");
            Assert.DoesNotContain("Add to Game", Get("applied"));
            Assert.DoesNotContain("Compiled, not applied", Get("applied"));
            StringAssert.Contains(Get("applied"), ">Undo<");

            // Replace with nothing new: there, disabled, and the reason on the span around it
            string Disabled(string why) =>
                $@"<span title=""{why}""[^>]*><button(?![^>]*(title|onclick))[^>]* disabled>Replace</button></span>";
            StringAssert.Matches(Get("applied"), new Regex(Disabled("Nothing to gain: [^\"]*")));
            StringAssert.Matches(Get("onlyGame"), new Regex(Disabled(
                "Nothing to gain: the game already has all of these shaders\\. Replacing would remove 2 shaders that only the game&#39;s cache has\\.")));
            StringAssert.Matches(Get("same"), new Regex(Disabled("Nothing to gain: the game&#39;s cache already has exactly these shaders\\.")));
            StringAssert.Matches(Get("runningNothingNew"), new Regex(Disabled("Close the game first")));
            Assert.DoesNotContain("Nothing to gain", Get("runningNothingNew"));
            StringAssert.Matches(Get("fresh"), new Regex(@"<button[^>]*onclick=""cacheAction\('cache-replace', '1'\)"" title=""[^""]*"">Replace</button>"));
            StringAssert.Matches(Get("runningNew"), new Regex(@"<button[^>]*'cache-replace'[^>]* disabled title=""Close the game first"">Replace</button>"));
            Assert.DoesNotContain("Nothing to gain", Get("fresh"));

            Assert.AreEqual("Compiled|Compiled (+4 new)|Compiled (Partial)|Compiled", Get("apartLabels"));
            Assert.AreEqual("Cached (Ready)|Cached (+4 new)|Cached (Partial)|Cache Installed", Get("inPlaceLabels"));

            // every button on a card explains itself, on itself or on the span around it, once
            var buttons = Regex.Matches(Get("grids"), @"(<span title=""[^""]*""[^>]*>)?(<button\b(?:[^>""]|""[^""]*"")*>)");
            Assert.IsNotEmpty(buttons);
            foreach (Match button in buttons)
                Assert.AreEqual(1, Regex.Count(button.Value, @"\stitle="""), button.Value);

            const string compile = "Compile every shader found in the game&#39;s files, plus your recorded ones. This can take hours in some games.";
            const string keeps = "Delete only what Shaderless compiled for this game. The game&#39;s own cache and the backups are kept.";
            const string safe = " Safe here: the game already has all of these shaders.";
            const string swap = "Swap the game&#39;s cache for the compiled one.";
            const string undo = " Undo restores the previous cache.";
            StringAssert.Contains(Get("fresh"), $"title=\"{compile}\"");
            StringAssert.Contains(Get("recorded"), $"title=\"{compile} Recorded Only is much faster.\"");
            StringAssert.Contains(Get("fresh"), "title=\"Copy only the missing shaders into the game&#39;s cache. Nothing is removed, and Undo restores the previous cache.\"");
            StringAssert.Contains(Get("fresh"), $"title=\"{swap} Removes 2 shaders that only the game&#39;s cache has.{undo}\"");
            StringAssert.Contains(Get("recorded"), $"title=\"{swap}{undo}\"");
            StringAssert.Contains(Get("applied"), "title=\"Restore the game&#39;s cache from the backup made before the last change.\"");
            StringAssert.Contains(Get("fresh"), "title=\"Stop compiling. What is already compiled is kept.\"");
            StringAssert.Contains(Get("applied"), $"title=\"{keeps}{safe}\"");
            foreach (var unsafeCard in new[] { "fresh", "problem", "nothingCommon" })
                StringAssert.Contains(Get(unsafeCard), $"title=\"{keeps}\"");
            StringAssert.Contains(Get("nvidia"), "title=\"Delete compiled shader cache on disk for this game\"");
            StringAssert.Contains(Get("runningNew"), "title=\"Close the game before compiling shaders\"");
            StringAssert.Contains(Get("runningNew"), "title=\"Close the game before clearing its shader cache\"");
            StringAssert.Contains(Get("clearConfirm"), "The card goes back to Needs Pre-Compilation.");
            Assert.DoesNotContain("The card goes back", Get("clearInPlaceConfirm"));

            Assert.DoesNotContain("Clear Cache", Get("cleared"), "nothing compiled: the Steam cache isn't ours to clear");
            StringAssert.Contains(Get("nvidia"), "Clear Cache");
            Assert.DoesNotContain("Add to Game", Get("nvidia"));

            StringAssert.Contains(Part("active", "banner"),
                "Offline session running. Close the game when you are done; the folder is restored automatically in a few seconds.");
            StringAssert.Contains(Part("active", "banner"), "offline-notice-active");
            Assert.DoesNotContain("CMD", Part("active", "banner"));
            Assert.DoesNotContain("Do not open", Part("active", "banner"));
            StringAssert.Contains(Part("active", "grid"), "Offline Session Running");
            StringAssert.Contains(Part("pending", "banner"), "CMD");
            Assert.DoesNotContain("offline-notice-active", Part("pending", "banner"));
            StringAssert.Contains(Part("pending", "grid"), "Offline Session Pending");
            Assert.DoesNotContain("Offline Session", Get("gone"));

            var posted = json.RootElement.GetProperty("posted").EnumerateArray().Select(p => p.ToString()).ToList();
            Assert.IsTrue(posted.Any(p => p.Contains("confirm-compile") && p.Contains("true")), string.Join('\n', posted));
            Assert.IsTrue(posted.Any(p => p.Contains("cache-add") && p.Contains("\"yes\":true")), string.Join('\n', posted));
            StringAssert.Contains(json.RootElement.GetProperty("confirms")[0].GetString()!, "about 3 hours");
        }
        finally { Directory.Delete(dir, true); }
    }
}
