import path from 'node:path';
import type { Page } from '@playwright/test';

/**
 * 導入ガイド（https://ec-auth.io/guide/）に載せる、お客様側の画面のスクリーンショットを撮る。
 *
 * GUIDE_SHOTS=1 のときだけ動き、E2ETests/guide-screenshots/ に書き出す。CI はこれを artifact
 * （guide-screenshots）に上げる。画像は ecauth-website の static/images/guide/ に置く。
 *
 * 専用の spec を持たず結合 E2E の途中で撮るのは、お客様側の画面を出すのに、申込で払い出した
 * お客様用の Client と、パスキーを登録した会員が要るため。撮影の失敗でテストを落とさない。
 */
const OUT = path.join(__dirname, '..', '..', 'guide-screenshots');

/** 本文の領域。ヘッダーやフッターを入れずに撮るための候補（4 系、2 系の順） */
const MAIN_SELECTORS = ['.ec-layoutRole__main', '#main_column'];

/** 画面に出ているテスト用のメールアドレスを、撮る間だけ見本に差し替える（撮ったら元に戻す） */
const SAMPLE_EMAIL = 'taro@example.jp';

async function swapTestEmails(page: Page, restore: boolean): Promise<void> {
  await page.evaluate(
    ({ sample, restore }) => {
      const w = window as unknown as { __guideShotTexts?: Array<[Text, string]> };
      if (restore) {
        for (const [node, text] of w.__guideShotTexts ?? []) {
          node.data = text;
        }
        w.__guideShotTexts = [];
        return;
      }
      const saved: Array<[Text, string]> = [];
      const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
      for (let node = walker.nextNode() as Text | null; node; node = walker.nextNode() as Text | null) {
        if (/[\w.+-]+@e2e\.ec-auth\.io/.test(node.data)) {
          saved.push([node, node.data]);
          node.data = node.data.replace(/[\w.+-]+@e2e\.ec-auth\.io/g, sample);
        }
      }
      w.__guideShotTexts = saved;
    },
    { sample: SAMPLE_EMAIL, restore }
  );
}

interface GuideShotOptions {
  /** 撮る前に開く URL。撮るためだけの移動は、ここに渡して撮影と同じ扱い（無効なら何もしない、失敗しても落とさない）にする */
  url?: string;
  /** 撮る要素。省くと本文の領域（無ければページ全体） */
  selector?: string;
}

export async function guideShot(page: Page, name: string, options: GuideShotOptions = {}): Promise<void> {
  if (!process.env.GUIDE_SHOTS) {
    return;
  }
  try {
    if (options.url) {
      await page.goto(options.url);
    }
    await swapTestEmails(page, false);
    for (const candidate of options.selector ? [options.selector] : MAIN_SELECTORS) {
      const main = page.locator(candidate).first();
      if ((await main.count()) > 0) {
        await main.screenshot({ path: path.join(OUT, `${name}.png`) });
        return;
      }
    }
    await page.screenshot({ path: path.join(OUT, `${name}.png`), fullPage: true });
  } catch (e) {
    console.log(`[guide-shot] ${name}: ${(e as Error).message}`);
  } finally {
    await swapTestEmails(page, true).catch(() => {});
  }
}
