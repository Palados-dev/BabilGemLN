let puppeteer;
try {
  puppeteer = require("puppeteer-core");
} catch (_) {
  puppeteer = require("puppeteer");
}
const readline = require("readline");

process.on("unhandledRejection", (reason) => {
  console.error("[WARN] Unhandled Rejection in YandexTranslate.js:", reason);
});

(async () => {
  function formatYandexLang(l) {
    if (!l || l === "auto") return "auto";
    const low = l.toLowerCase();
    if (low === "zh-cn" || low === "zh-tw") return "zh";
    return l;
  }

  const defaultSl = formatYandexLang(process.argv[2] || "ja");
  const defaultTl = formatYandexLang(process.argv[3] || "tr");
  const port = process.argv[4] || "9222";
  const guardTimeoutMs = Math.max(5500, parseInt(process.argv[5] || "16000", 10) || 16000);

  console.log(`Connecting to running Chrome for Yandex Translate on port ${port}...`);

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
  let page = pages.find(p => p.url().includes("translate.yandex"));
  if (!page) {
    page = (pages && pages.length > 0) ? pages[0] : await browser.newPage();
  }
  const expectedUrlPart = `source_lang=${defaultSl}&target_lang=${defaultTl}`;

  if (!page.url().includes("translate.yandex") || !page.url().includes(expectedUrlPart)) {
    await page.goto(`https://translate.yandex.com/?source_lang=${defaultSl}&target_lang=${defaultTl}`, {
      waitUntil: "domcontentloaded",
      timeout: 45000
    }).catch(() => {});
  }

  const inputSelector = "#fakeArea, #textarea, textarea.textlayer_src";
  await page.waitForSelector(inputSelector, { timeout: 60000 });

  // 1. Establish CDP session for background focus & lifecycle control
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

  // Helper to ensure page is alive and on Yandex Translate
  async function ensurePageReady() {
    try {
      if (!page || page.isClosed()) {
        const pagesList = await browser.pages();
        page = pagesList.find(p => p.url().includes("translate.yandex")) || ((pagesList && pagesList.length > 0) ? pagesList[0] : await browser.newPage());
        cdp = null;
        await ensureCdpSession();
      }
      if (!page.url().includes("translate.yandex")) {
        await page.goto(`https://translate.yandex.com/`, {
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

  // Dual-layer translation tracking
  let pendingTranslation = null;
  let receivedTranslation = null;

  page.on('response', async (res) => {
    try {
      const url = res.url();
      if (url.includes('tr.json/translate') && res.request().method() === 'POST') {
        const postData = res.request().postData();
        if (postData && pendingTranslation) {
          const params = new URLSearchParams(postData);
          const reqText = params.getAll('text').join('\n') || params.get('text') || '';
          const normReq = reqText.replace(/\r\n/g, '\n').trim();
          const normPending = pendingTranslation.replace(/\r\n/g, '\n').trim();

          if (normReq && normReq === normPending) {
            const json = await res.json().catch(() => null);
            if (json && json.text && Array.isArray(json.text) && json.text.length > 0) {
              receivedTranslation = json.text.join('\n');
            }
          }
        }
      }
    } catch (_) {}
  });

  console.log("__READY__ - Yandex Translation Bot Active!");

  function getTranslation() {
    return page.evaluate(() => {
      const full = document.querySelector('span[data-complaint-type="fullTextTranslation"]');
      if (full && full.innerText && full.innerText.trim()) return full.innerText.trim();

      const dst = document.querySelector('#translation');
      if (dst && dst.innerText && dst.innerText.trim()) return dst.innerText.trim();

      const chunks = document.querySelectorAll('.translation-word, .translation-chunk, span.textlayer_dst');
      if (chunks && chunks.length > 0) {
        return Array.from(chunks).map(c => c.innerText).join('').trim();
      }
      return "";
    });
  }

  async function translate(text) {
    if (!text || !text.trim()) return text;
    try {
      await ensurePageReady();
      await ensureCdpSession();
      pendingTranslation = text;
      receivedTranslation = null;

      // 1. Clear previous input and translation state
      await page.evaluate(() => {
        const clearBtn = document.querySelector('#clearButton');
        if (clearBtn) clearBtn.click();

        const ta = document.querySelector('#textarea') || document.querySelector('textarea');
        if (ta) {
          const nativeSetter = Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, "value")?.set;
          if (nativeSetter) nativeSetter.call(ta, "");
          else ta.value = "";
          ta.dispatchEvent(new Event('input', { bubbles: true }));
        }

        const fake = document.querySelector('#fakeArea');
        if (fake) {
          fake.innerText = "";
          fake.dispatchEvent(new Event('input', { bubbles: true }));
        }

        const tr = document.querySelector('#translation');
        if (tr) {
          tr.innerText = "";
        }
      }).catch(() => {});

      await new Promise(r => setTimeout(r, 60));

      // 2. Set new input text
      await page.evaluate((v) => {
        const fake = document.querySelector('#fakeArea');
        const ta = document.querySelector('#textarea') || document.querySelector('textarea');

        if (ta) {
          const nativeSetter = Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, "value")?.set;
          if (nativeSetter) {
            nativeSetter.call(ta, v);
          } else {
            ta.value = v;
          }
          ta.dispatchEvent(new Event('focus', { bubbles: true }));
          ta.dispatchEvent(new Event('input', { bubbles: true }));
          ta.dispatchEvent(new Event('change', { bubbles: true }));
        }
        if (fake) {
          fake.focus();
          fake.innerText = v;
          fake.dispatchEvent(new Event('input', { bubbles: true }));
        }
      }, text);

      let prev = "";
      let stable = 0;

      // 3. Wait for verified API response or stable DOM translation
      for (let i = 0; i < 150; i++) {
        await new Promise(r => setTimeout(r, 50));

        // Layer A: Verified API response match
        if (receivedTranslation && receivedTranslation.trim()) {
          const result = receivedTranslation.trim();
          pendingTranslation = null;
          return result;
        }

        // Layer B: DOM translation
        const current = await getTranslation();
        if (current && current.length > 0) {
          if (current === prev) {
            stable++;
            if (stable >= 4) {
              pendingTranslation = null;
              return current;
            }
          } else {
            stable = 0;
          }
          prev = current;
        }
      }

      pendingTranslation = null;
      const finalDom = await getTranslation();
      return receivedTranslation || finalDom || prev || text;
    } catch (err) {
      pendingTranslation = null;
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

  const rl = readline.createInterface({
    input: process.stdin,
    output: process.stdout,
  });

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
      const sl = formatYandexLang(parts[1]);
      const tl = formatYandexLang(parts[2]);
      pendingTranslation = null;
      receivedTranslation = null;
      try {
        await page.goto(`https://translate.yandex.com/?source_lang=${sl}&target_lang=${tl}`, {
          waitUntil: "domcontentloaded",
          timeout: 15000
        }).catch(() => {});
        await page.waitForSelector(inputSelector, { timeout: 10000 }).catch(() => {});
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
  console.error(`[FATAL] YandexTranslate.js error: ${err && err.stack ? err.stack : err}`);
  process.exit(1);
});
