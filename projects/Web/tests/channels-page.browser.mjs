import assert from 'node:assert/strict'
import { after, before, test } from 'node:test'
import { chromium } from 'playwright'

const origin = `http://127.0.0.1:${process.env.PULSAS_WEB_TEST_PORT ?? 5179}`
let browser
before(async () => { browser = await chromium.launch({ executablePath: process.env.CHROMIUM_EXECUTABLE ?? '/usr/bin/chromium' }) })
after(async () => { await browser?.close() })

test('registered kitchen-sink specimens retain fixture directory and message selection controls', async () => {
  const page = await browser.newPage({ viewport: { width: 390, height: 900 }, reducedMotion: 'reduce', isMobile: true, hasTouch: true })
  const errors = []
  const blocked = []
  page.on('pageerror', error => errors.push(error.message))
  await page.routeWebSocket('**/*', socket => socket.close())
  await page.route('**/*', route => {
    const target = new URL(route.request().url())
    if (target.origin !== origin || /^\/(api|graphql)(\/|$)/.test(target.pathname)) {
      blocked.push(target.href)
      return route.abort()
    }
    return route.continue()
  })
  try {
    await page.goto(`${origin}/kitchen-sink#ks-chat-heading`)
    const specimen = page.getByRole('region', { name: 'Channel browser', exact: true })
    await specimen.waitFor()
    await specimen.scrollIntoViewIfNeeded()
    const selected = specimen.getByRole('button', { name: 'Browse Field test', exact: true })
    assert.equal(await selected.getAttribute('aria-current'), 'true')
    const message = specimen.getByRole('button', { name: /^Inspect message from Jonas/ })
    assert.ok(await message.locator('.channel-message-counts').isVisible(), 'Legacy counts remain isolated in the specimen')
    await message.press('Space')
    assert.equal(await message.getAttribute('aria-pressed'), 'true')
    assert.ok(await specimen.getByText('Message selected', { exact: true }).isVisible())
    await message.press('Enter')
    assert.equal(await message.getAttribute('aria-pressed'), 'false')
    await specimen.getByRole('button', { name: 'Browse #off-grid', exact: true }).click()
    assert.ok(await specimen.getByText('No messages in this channel', { exact: true }).isVisible())
    await page.evaluate(() => { document.documentElement.style.fontSize = '20px' })
    const long = specimen.getByRole('button', { name: /^Inspect message from Kaunas \/ portable field station/ })
    await long.scrollIntoViewIfNeeded()
    assert.ok(await long.evaluate(node => node.scrollWidth <= node.clientWidth && [...node.querySelectorAll('span')].every(part => part.scrollWidth <= part.clientWidth)), 'Long sender and unbroken token wrap inside the shared row')
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth))
    assert.deepEqual(errors, [])
    assert.deepEqual(blocked, [])
  } finally { await page.close() }
})
