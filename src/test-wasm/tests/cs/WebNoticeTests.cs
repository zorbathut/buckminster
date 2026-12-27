using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using Buckminster.Host.Web;
using NUnit.Framework;

namespace Buckminster.Tests;

// The page side of the render-failure notice, as a test drives it: the RLL's announcement (src/rll/js/library_buckminster_rll.js) dispatched by hand, and the notice host.js draws read back.
internal static partial class WebNoticePage
{
    private const string Module = "buckminster-web-notice-test";

    private const string Script = """
        export function announce(stage, message, adapterUnavailable, gpu, secureContext) { window.dispatchEvent(new CustomEvent('buckminster-render-failed', { detail: { stage, message, adapterUnavailable, gpu, secureContext, worker: false } })); }
        export function noticeCount() { return document.querySelectorAll('.buckminster-notice').length; }
        export function diagnosis() { return document.querySelector('.buckminster-notice').dataset.diagnosis; }
        export function advice() { return [...document.querySelector('.buckminster-notice').children].filter(element => !element.matches('pre')).map(element => element.textContent).join('\n'); }
        export function facts() { return [...document.querySelectorAll('.buckminster-notice pre[data-facts]')].map(element => element.textContent); }
        export function noticeHasFocus() { return document.activeElement === document.querySelector('.buckminster-notice'); }
        export function inertCount() { return document.querySelectorAll('body > [inert]').length; }
        export function addElement() { const element = document.createElement('div'); document.body.append(element); return element; }
        export function isInert(element) { return element.inert; }
        export function removeElement(element) { element.remove(); }
        // A turn, so the host's MutationObserver has seen the page's changes.
        export function turn() { return new Promise(resolve => setTimeout(resolve, 0)); }
        export function removeNotices() { document.querySelectorAll('.buckminster-notice').forEach(element => element.remove()); }
        """;

    // The host's page script, whose listener draws the notice, and this one.
    public static async Task Import()
    {
        await HostWeb.ImportHostScript();
        await JSHost.ImportAsync(Module, "data:text/javascript;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Script)));
    }

    [JSImport("announce", Module)]
    public static partial void Announce(string stage, string message, bool adapterUnavailable, bool gpu, bool secureContext);

    [JSImport("noticeCount", Module)]
    public static partial int NoticeCount();

    [JSImport("diagnosis", Module)]
    public static partial string Diagnosis();

    // The notice's words, without its facts.
    [JSImport("advice", Module)]
    public static partial string Advice();

    [JSImport("facts", Module)]
    public static partial string[] Facts();

    [JSImport("noticeHasFocus", Module)]
    public static partial bool NoticeHasFocus();

    [JSImport("inertCount", Module)]
    public static partial int InertCount();

    [JSImport("addElement", Module)]
    public static partial JSObject AddElement();

    [JSImport("isInert", Module)]
    public static partial bool IsInert(JSObject element);

    [JSImport("removeElement", Module)]
    public static partial void RemoveElement(JSObject element);

    [JSImport("turn", Module)]
    public static partial Task Turn();

    [JSImport("removeNotices", Module)]
    public static partial void RemoveNotices();

    [JSImport("renderFailureWords", ModulePlatformWeb.JsModule)]
    public static partial string Words(string diagnosis);

    [JSImport("renderFailureDiagnoses", ModulePlatformWeb.JsModule)]
    public static partial string[] Diagnoses();

    [JSImport("diagnoseRenderFailure", ModulePlatformWeb.JsModule)]
    public static partial string Diagnose(string stage, bool adapterUnavailable, bool gpu, bool secureContext, bool pageGpu, string userAgent, string platform);
}

// The notice a page shows when the engine can't draw, browser only. The notice is the page's, outliving any engine, so each test clears it as it starts (async: the wasm runner keeps fixture hooks synchronous) and again after.
[TestFixture]
[RequiresBrowser]
public class WebNoticeTests
{
    private const string FirefoxLinux = "Mozilla/5.0 (X11; Linux x86_64; rv:161.0) Gecko/20100101 Firefox/161.0";
    private const string FirefoxAndroid = "Mozilla/5.0 (Android 15; Mobile; rv:161.0) Gecko/161.0 Firefox/161.0";
    private const string ChromeLinux = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36";
    private const string ChromeWindows = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36";
    private const string ChromeOs = "Mozilla/5.0 (X11; CrOS x86_64 14541.0.0) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36";
    private const string ChromeAndroid = "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Mobile Safari/537.36";
    private const string ChromeMac = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36";
    private const string EdgeMac = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0";
    private const string FirefoxMac = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10.15; rv:161.0) Gecko/20100101 Firefox/161.0";
    private const string SafariMac = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.1 Safari/605.1.15";
    // An iPad's Safari asks for desktop sites, and says what a Mac's Safari says.
    private const string IpadSafariDesktop = SafariMac;
    private const string SafariIphone = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_6 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.6 Mobile/15E148 Safari/604.1";
    private const string ChromeIphone = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_6 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/143.0.0.0 Mobile/15E148 Safari/604.1";
    private const string FirefoxIphone = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_6 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) FxiOS/143.0 Mobile/15E148 Safari/605.1.15";
    private const string SamsungAndroid = "Mozilla/5.0 (Linux; Android 14; SM-S921B) AppleWebKit/537.36 (KHTML, like Gecko) SamsungBrowser/28.0 Chrome/130.0.0.0 Mobile Safari/537.36";

    private static async Task Begin()
    {
        await WebNoticePage.Import();
        WebNoticePage.RemoveNotices();
        await WebNoticePage.Turn();
    }

    [TearDown]
    public void RemoveNotices()
    {
        WebNoticePage.RemoveNotices();
    }

    private sealed record DiagnoseCase(string Name, string Stage, bool AdapterUnavailable, bool Gpu, bool SecureContext, bool PageGpu, string UserAgent, string Expected)
    {
        // navigator.userAgentData's platform; empty where the browser has none.
        public string Platform { get; init; } = "";
    }

    // One test over a table, since an async test (the host module must be imported first) takes no parameters.
    [Test]
    public async Task Diagnose_EachCase()
    {
        await Begin();
        DiagnoseCase[] cases = DiagnoseCases();
        Assert.Multiple(() =>
        {
            foreach (DiagnoseCase test in cases)
            {
                Assert.That(WebNoticePage.Diagnose(test.Stage, test.AdapterUnavailable, test.Gpu, test.SecureContext, test.PageGpu, test.UserAgent, test.Platform), Is.EqualTo(test.Expected), test.Name);
            }
        });
    }

    private static DiagnoseCase[] DiagnoseCases()
    {
        return
        [
            new DiagnoseCase("an insecure context is the deployer's", "adapter", true, false, false, false, FirefoxLinux, "insecure-context"),
            new DiagnoseCase("desktop Firefox without WebGPU is the pref", "adapter", true, false, true, false, FirefoxLinux, "firefox-pref"),
            new DiagnoseCase("a Firefox worker without WebGPU while the page has it is unknown", "adapter", true, false, true, true, FirefoxLinux, "unknown"),
            new DiagnoseCase("Android's Firefox without WebGPU is Firefox for Android", "adapter", true, false, true, false, FirefoxAndroid, "firefox-android"),
            new DiagnoseCase("Android's Firefox refusing the adapter is refused", "adapter", true, true, true, true, FirefoxAndroid, "adapter-refused"),
            new DiagnoseCase("Firefox on an Intel Mac refusing the adapter is refused", "adapter", true, true, true, true, FirefoxMac, "adapter-refused"),
            new DiagnoseCase("Firefox on an Intel Mac without WebGPU is the pref", "adapter", true, false, true, false, FirefoxMac, "firefox-pref"),
            new DiagnoseCase("Chrome on Linux without WebGPU is the flag", "adapter", true, false, true, false, ChromeLinux, "chrome-flag"),
            new DiagnoseCase("a Chrome worker on Linux without WebGPU while the page has it is unknown", "adapter", true, false, true, true, ChromeLinux, "unknown"),
            new DiagnoseCase("Chrome on Windows without WebGPU is not the flag", "adapter", true, false, true, false, ChromeWindows, "api-missing"),
            new DiagnoseCase("ChromeOS without WebGPU is not the flag", "adapter", true, false, true, false, ChromeOs, "api-missing"),
            new DiagnoseCase("Android's Chrome without WebGPU is not the flag", "adapter", true, false, true, false, ChromeAndroid, "android-device"),
            new DiagnoseCase("Chrome on Linux refusing the adapter is the flag", "adapter", true, true, true, true, ChromeLinux, "chrome-flag"),
            new DiagnoseCase("an Android tablet's Chrome asking for desktop sites is the device, by its platform", "adapter", true, true, true, true, ChromeLinux, "android-device") { Platform = "Android" },
            new DiagnoseCase("an adapter request error on Chrome on Linux is unknown", "adapter", false, true, true, true, ChromeLinux, "unknown"),
            new DiagnoseCase("an adapter request error on Android's Chrome is unknown", "adapter", false, true, true, true, ChromeAndroid, "unknown"),
            new DiagnoseCase("an Android Chrome worker without WebGPU while the page has it is unknown", "adapter", true, false, true, true, ChromeAndroid, "unknown"),
            new DiagnoseCase("Android's Chrome refusing the adapter is the device", "adapter", true, true, true, true, ChromeAndroid, "android-device"),
            new DiagnoseCase("a Chromium browser on Android refusing the adapter is the device", "adapter", true, true, true, true, SamsungAndroid, "android-device"),
            new DiagnoseCase("ChromeOS refusing the adapter is refused", "adapter", true, true, true, true, ChromeOs, "adapter-refused"),
            new DiagnoseCase("Chrome on Windows refusing the adapter is refused", "adapter", true, true, true, true, ChromeWindows, "adapter-refused"),
            new DiagnoseCase("a Mac's Safari without WebGPU is the system update", "adapter", true, false, true, false, SafariMac, "apple-update"),
            new DiagnoseCase("an iPad's Safari, which says Macintosh, without WebGPU is the system update", "adapter", true, false, true, false, IpadSafariDesktop, "apple-update"),
            new DiagnoseCase("an iPhone's Safari without WebGPU is the system update", "adapter", true, false, true, false, SafariIphone, "apple-update"),
            new DiagnoseCase("an iPhone's Chrome without WebGPU is the system update", "adapter", true, false, true, false, ChromeIphone, "apple-update"),
            new DiagnoseCase("an iPhone's Firefox without WebGPU is the system update", "adapter", true, false, true, false, FirefoxIphone, "apple-update"),
            new DiagnoseCase("a Mac's Safari refusing the adapter is the system's", "adapter", true, true, true, true, SafariMac, "apple-refused"),
            new DiagnoseCase("an iPad's Safari refusing the adapter is the system's", "adapter", true, true, true, true, IpadSafariDesktop, "apple-refused"),
            new DiagnoseCase("an iPhone's Safari refusing the adapter is the system's", "adapter", true, true, true, true, SafariIphone, "apple-refused"),
            new DiagnoseCase("an iPhone's Chrome refusing the adapter is the system's", "adapter", true, true, true, true, ChromeIphone, "apple-refused"),
            new DiagnoseCase("an iPhone's Firefox refusing the adapter is the system's", "adapter", true, true, true, true, FirefoxIphone, "apple-refused"),
            new DiagnoseCase("Chrome on a Mac refusing the adapter is refused", "adapter", true, true, true, true, ChromeMac, "adapter-refused"),
            new DiagnoseCase("Chrome on a Mac without WebGPU is missing", "adapter", true, false, true, false, ChromeMac, "api-missing"),
            new DiagnoseCase("Edge on a Mac without WebGPU is missing", "adapter", true, false, true, false, EdgeMac, "api-missing"),
            new DiagnoseCase("a null adapter is refused", "adapter", true, true, true, true, FirefoxLinux, "adapter-refused"),
            new DiagnoseCase("an adapter request error is unknown", "adapter", false, true, true, true, FirefoxLinux, "unknown"),
            new DiagnoseCase("a device failure is unknown", "device", false, true, true, true, FirefoxLinux, "unknown"),
            new DiagnoseCase("a probe failure is unknown", "probe", false, true, true, true, FirefoxLinux, "unknown"),
            new DiagnoseCase("an instance failure is unknown", "instance", false, false, true, false, FirefoxLinux, "unknown"),
        ];
    }

    [Test]
    public async Task Announcement_ShowsOneNoticeWithItsFacts()
    {
        await Begin();
        WebNoticePage.Announce("device", "device request ended with status 4: test failure", false, true, true);
        Assert.That(WebNoticePage.NoticeCount(), Is.EqualTo(1));
        Assert.That(WebNoticePage.Diagnosis(), Is.EqualTo("unknown"));
        Assert.That(WebNoticePage.Advice(), Is.Not.Empty);
        string[] facts = WebNoticePage.Facts();
        Assert.That(facts, Has.Length.EqualTo(1));
        Assert.That(facts[0], Does.Contain("device request ended with status 4: test failure"), "the failure's message is among the facts shown");
    }

    [Test]
    public async Task Notice_TakesFocus_AndLeavesThePageBehindItInert_UntilItGoes()
    {
        await Begin();
        int inertBefore = WebNoticePage.InertCount();
        WebNoticePage.Announce("device", "test failure", false, true, true);
        Assert.That(WebNoticePage.NoticeHasFocus(), Is.True, "focus leaves the canvas, which blocks the browser's keys");
        Assert.That(WebNoticePage.InertCount(), Is.GreaterThan(inertBefore), "what was there before is inert");
        JSObject later = WebNoticePage.AddElement();
        await WebNoticePage.Turn();
        Assert.That(WebNoticePage.IsInert(later), Is.True, "what comes after is inert too");
        WebNoticePage.RemoveNotices();
        await WebNoticePage.Turn();
        Assert.That(WebNoticePage.IsInert(later), Is.False);
        Assert.That(WebNoticePage.InertCount(), Is.EqualTo(inertBefore), "removing the notice gives back exactly what it made inert");
        WebNoticePage.RemoveElement(later);
    }

    [Test]
    public async Task RepeatedFailure_AddsItsFactsOnce()
    {
        await Begin();
        WebNoticePage.Announce("device", "the same failure", false, true, true);
        WebNoticePage.Announce("device", "the same failure", false, true, true);
        Assert.That(WebNoticePage.Facts(), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task SecondAnnouncement_KeepsOneNotice_AndAddsItsFacts()
    {
        await Begin();
        WebNoticePage.Announce("probe", "first failure", false, true, true);
        WebNoticePage.Announce("device", "second failure", false, true, true);
        Assert.That(WebNoticePage.NoticeCount(), Is.EqualTo(1));
        string[] facts = WebNoticePage.Facts();
        Assert.That(facts, Has.Length.EqualTo(2));
        Assert.That(facts[1], Does.Contain("second failure"));
    }

    // The diagnoses with words are exactly those the cases reach, so none is unreachable or wordless, and each reads differently (no copy pinned).
    [Test]
    public async Task EveryDiagnosis_IsReachable_AndHasWordsOfItsOwn()
    {
        await Begin();
        string[] diagnoses = WebNoticePage.Diagnoses();
        Assert.That(diagnoses, Is.EquivalentTo(DiagnoseCases().Select(test => test.Expected).Distinct()));
        List<string> words = new List<string>();
        foreach (string diagnosis in diagnoses)
        {
            words.Add(WebNoticePage.Words(diagnosis));
        }
        Assert.That(words, Has.None.Empty);
        Assert.That(words, Is.Unique);
    }

    [Test]
    public async Task Words_OfAnUnknownDiagnosis_Throw()
    {
        await Begin();
        Assert.That(() => WebNoticePage.Words("not-a-diagnosis"), Throws.InstanceOf<JSException>());
    }
}
