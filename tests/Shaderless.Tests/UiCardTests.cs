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
          return { grid: elements['game-grid'].innerHTML, banner: elements['offline-banner'].innerHTML };
        };
        const out = {};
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
