let puppeteer;
try {
  puppeteer = require("puppeteer-core");
} catch (_) {
  puppeteer = require("puppeteer");
}
const readline = require("readline");

process.on("unhandledRejection", (reason) => {
  console.error("[WARN] Unhandled Rejection in GoogleTranslate.js:", reason);
});

(async () => {
  const defaultSl = process.argv[2] || "ja";
  const defaultTl = process.argv[3] || "tr";
  const port = process.argv[4] || "9222";
  const guardTimeoutMs = Math.max(5500, parseInt(process.argv[5] || "16000", 10) || 16000);
  const maxPollSteps = Math.max(150, Math.ceil((guardTimeoutMs - 500) / 50));

  console.log(`Connecting to running Chrome on port ${port}...`);

  let browser = null;
  const maxRetries = 30;
  for (let attempt = 1; attempt <= maxRetries; attempt++) {
    try {
      browser = await puppeteer.connect({
        browserURL: `http://127.0.0.1:${port}`,
        defaultViewport: null
      });
      if (browser) break;
    } catch (err) {
      if (attempt === maxRetries) {
        throw new Error(`Failed to connect to Chrome on port ${port} after ${maxRetries} attempts: ${err.message}`);
      }
      await new Promise(r => setTimeout(r, 500));
    }
  }

  const pages = await browser.pages();
  let page = (pages && pages.length > 0) ? pages[0] : await browser.newPage();

  const expectedUrlPart = `sl=${defaultSl}&tl=${defaultTl}`;

  if (!page.url().includes("translate.google.com") || !page.url().includes(expectedUrlPart)) {
    await page.goto(`https://translate.google.com/?hl=en&sl=${defaultSl}&tl=${defaultTl}&op=translate`, {
      waitUntil: "domcontentloaded",
      timeout: 30000
    }).catch(() => {});
  }

  const inputSelector = "textarea[aria-label='Source text'], textarea.er8xn";
  const outputSelector = "span.ryNqvb";

  await page.waitForSelector(inputSelector, { timeout: 60000 });

  // 1. Establish CDP session for background focus and lifecycle control
  let cdp = null;
  async function ensureCdpSession() {
    try {
      if (!cdp && page && !page.isClosed()) {
        cdp = await page.target().createCDPSession();
      }
      if (cdp) {
        await cdp.send('Emulation.setFocusEmulationEnabled', { enabled: true }).catch(() => {});
        await cdp.send('Page.setWebLifecycleState', { state: 'active' }).catch(() => {});
      }
    } catch (_) {
      cdp = null;
    }
  }
  await ensureCdpSession();

  // Helper to ensure page is alive and on Google Translate
  async function ensurePageReady() {
    try {
      if (!page || page.isClosed()) {
        const pagesList = await browser.pages();
        page = (pagesList && pagesList.length > 0) ? pagesList[0] : await browser.newPage();
        cdp = null;
        await ensureCdpSession();
      }
      if (!page.url().includes("translate.google.com")) {
        await page.goto(`https://translate.google.com/?hl=en&op=translate`, {
          waitUntil: "domcontentloaded",
          timeout: 25000
        }).catch(() => {});
        await page.waitForSelector(inputSelector, { timeout: 15000 }).catch(() => {});
        cdp = null;
        await ensureCdpSession();
      }
    } catch (_) {}
  }

  // 2. Synthetic wake-up helper (simulates focus internally without OS activation)
  async function syntheticWakeUp() {
    try {
      await ensurePageReady();
      await ensureCdpSession();
      await page.focus(inputSelector).catch(() => {});
    } catch (_) {}
  }

  // 3. Keep-Alive Heartbeat Daemon: runs every 30 seconds
  setInterval(async () => {
    try {
      if (page && !page.isClosed()) {
        await ensureCdpSession();
        await page.evaluate(() => {
          window.__babil_last_keepalive = Date.now();
        }).catch(() => {});
      }
    } catch (_) {}
  }, 30000);

  console.log("__READY__ - Translation Bot Active!");

  const rl = readline.createInterface({
    input: process.stdin,
    output: process.stdout,
  });

  async function translate(text) {
    try {
      await ensurePageReady();
      await ensureCdpSession();
      await page.focus(inputSelector).catch(() => {});

      await page.evaluate((val, sel) => {
        const box = document.querySelector("div[jsname='W297wb']");
        if (box) box.innerText = "";
        document.querySelectorAll("span.ryNqvb").forEach(s => s.remove());
        const el = document.querySelector(sel);
        if (el) {
          const nativeInputValueSetter = Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, "value").set;
          nativeInputValueSetter.call(el, val);
          
          el.dispatchEvent(new Event('focus', { bubbles: true }));
          el.dispatchEvent(new Event('input', { bubbles: true }));
          el.dispatchEvent(new KeyboardEvent('keyup', { bubbles: true, key: ' ', code: 'Space' }));
        }
      }, text, inputSelector);

      let prev = "";
      let stable = 0;

      for (let i = 0; i < 150; i++) {
        await new Promise(r => setTimeout(r, 50)); 

        const current = await page.evaluate(() => {
          const box = document.querySelector("div[jsname='W297wb']");
          if (box && box.innerText.trim()) return box.innerText.trim();
          const spans = document.querySelectorAll("span.ryNqvb");
          if (spans.length) return Array.from(spans).map(span => span.innerText.trim()).join(" ");
          return "";
        });

        if (current && current === prev) {
          stable++;
          if (stable >= 6) {
            await page.evaluate((sel) => {
              const el = document.querySelector(sel);
              if (el) {
                const nativeInputValueSetter = Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, "value").set;
                nativeInputValueSetter.call(el, "");
                el.dispatchEvent(new Event('input', { bubbles: true }));
              }
            }, inputSelector);
            
            return current; 
          }
        } else {
          stable = 0; 
        }
        prev = current;
      }

      return prev || text;
    } catch (err) {
      return text;
    }
  }

  async function translateWithGuard(text) {
    const timeoutPromise = new Promise((resolve) => {
      setTimeout(() => resolve("__TIMEOUT__"), guardTimeoutMs);
    });
    const res = await Promise.race([translate(text), timeoutPromise]);
    if (res === "__TIMEOUT__") {
      await syntheticWakeUp();
      return text;
    }
    return res;
  }

  rl.on("line", async (line) => {
    const input = line.trim();
    if (!input) {
      process.stdout.write("EMPTY_INPUT\n");
      return;
    }

    if (input === "__exit__") {
      await page.close().catch(() => {}); 
      await browser.disconnect().catch(() => {});
      process.exit(0);
    }

    if (input === "__PING__") {
      process.stdout.write("__PONG__\n");
      return;
    }

    if (input === "__WAKE__") {
      await syntheticWakeUp();
      process.stdout.write("__AWAKE__\n");
      return;
    }

    if (input.startsWith("CHANGELANG@@")) {
      const parts = input.split("@@");
      const sl = parts[1];
      const tl = parts[2];
      try {
        await page.goto(`https://translate.google.com/?hl=en&sl=${sl}&tl=${tl}&op=translate`, {
          waitUntil: "domcontentloaded",
          timeout: 15000
        }).catch(() => {});
        const inputSelector = "textarea[aria-label='Source text'], textarea.er8xn";
        await page.waitForSelector(inputSelector, { timeout: 10000 }).catch(() => {});
        await page.evaluate(() => {
          const box = document.querySelector("div[jsname='W297wb']");
          if (box) box.innerText = "";
          document.querySelectorAll("span.ryNqvb").forEach(s => s.remove());
        }).catch(() => {});
        await ensureCdpSession();
      } catch (e) {}
      process.stdout.write("__LANG_CHANGED__\n");
      return;
    }

    const realInput = input.replace(/\\n/g, "\n");
    const translated = await translateWithGuard(realInput);
    const safeOutput = translated.replace(/\n/g, "\\n").trim();
    process.stdout.write(safeOutput + "\n");
  });
})().catch(err => {
  console.error(`[FATAL] GoogleTranslate.js error: ${err && err.stack ? err.stack : err}`);
  process.exit(1);
});
