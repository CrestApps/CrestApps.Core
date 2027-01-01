// Browser tests for the size of the message box: it grows with the message up to a limit, and scrolls from there.
//
// Runs against a static harness page, so no server, conversation or AI provider is involved.
const { test, expect } = require('@playwright/test');

const lines = count => Array.from({ length: count }, (_, i) => `Line ${i + 1}`).join('\n');
const heightOf = locator => locator.evaluate(element => element.getBoundingClientRect().height);
const isScrolling = locator => locator.evaluate(element => element.scrollHeight > element.clientHeight);

test.describe('message box', () => {
    test.beforeEach(async ({ page }) => {
        await page.setViewportSize({ width: 1280, height: 800 });
        await page.goto('/tests/realtime-client/message-box-harness.html');
        test.skip(!await page.evaluate(() => CSS.supports('field-sizing', 'content')), 'This browser cannot size a field to its content.');
    });

    for (const name of ['page', 'widget']) {
        test(`the box of the ${name} grows with the message, stops at its limit and is one line again when it is emptied`, async ({ page }) => {
            const box = page.locator(`#${name}-input`);
            const oneLine = await heightOf(box);

            await box.fill(lines(4));
            const fourLines = await heightOf(box);
            expect(fourLines).toBeGreaterThan(oneLine * 2);
            expect(await isScrolling(box)).toBe(false);

            // 12rem, which is less than 30% of this window.
            await box.fill(lines(60));
            expect(await heightOf(box)).toBe(192);
            expect(await isScrolling(box)).toBe(true);

            // The chat empties the box from its script when it sends the message.
            await box.evaluate(element => { element.value = ''; });
            expect(await heightOf(box)).toBe(oneLine);
        });
    }

    test('the box takes less of a low window', async ({ page }) => {
        await page.setViewportSize({ width: 1280, height: 400 });
        await page.locator('#page-input').fill(lines(60));

        expect(await heightOf(page.locator('#page-input'))).toBe(120);
    });

    test('a full box and many waiting messages leave the send button and the conversation in the smallest widget', async ({ page }) => {
        await page.locator('#widget-queue').evaluate(element => { element.hidden = false; });
        await page.locator('#widget-input').fill(lines(60));

        const panel = await page.locator('#panel').boundingBox();
        const send = await page.locator('#widget-send').boundingBox();

        expect(send.y + send.height).toBeLessThan(panel.y + panel.height);
        expect(await heightOf(page.locator('#widget-messages'))).toBeCloseTo(96, 0);
    });

    test('documents on top of that take room from the conversation, not from the send button', async ({ page }) => {
        await page.locator('#widget-queue').evaluate(element => { element.hidden = false; });
        await page.locator('#widget-documents').evaluate(element => { element.hidden = false; });
        await page.locator('#widget-input').fill(lines(60));

        const panel = await page.locator('#panel').boundingBox();
        const send = await page.locator('#widget-send').boundingBox();

        expect(send.y + send.height).toBeLessThan(panel.y + panel.height);
        expect(await heightOf(page.locator('#widget-messages'))).toBeGreaterThan(0);
    });

    test('an empty box is one line high, however little room its placeholder has', async ({ page }) => {
        const oneLine = await heightOf(page.locator('#widget-input'));

        await page.locator('#widget-voice').evaluate(element => { element.hidden = false; });
        await page.locator('#page-row').evaluate(element => { element.style.width = '120px'; });

        expect((await page.locator('#widget-input').boundingBox()).width).toBeLessThan(150);
        expect(await heightOf(page.locator('#widget-input'))).toBe(oneLine);
        expect(await heightOf(page.locator('#page-input'))).toBe(38);
    });
});
