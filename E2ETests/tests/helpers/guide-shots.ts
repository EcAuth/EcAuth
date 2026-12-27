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

export async function guideShot(page: Page, name: string): Promise<void> {
  if (!process.env.GUIDE_SHOTS) {
    return;
  }
  try {
    for (const selector of MAIN_SELECTORS) {
      const main = page.locator(selector).first();
      if ((await main.count()) > 0) {
        await main.screenshot({ path: path.join(OUT, `${name}.png`) });
        return;
      }
    }
    await page.screenshot({ path: path.join(OUT, `${name}.png`), fullPage: true });
  } catch (e) {
    console.log(`[guide-shot] ${name}: ${(e as Error).message}`);
  }
}
