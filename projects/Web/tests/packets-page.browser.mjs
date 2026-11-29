import assert from 'node:assert/strict'
import { after, before, test } from 'node:test'
import { chromium } from 'playwright'

const origin = `http://127.0.0.1:${process.env.PULSAS_WEB_TEST_PORT ?? 5173}`
let browser
before(async () => {
  browser = await chromium.launch({
    executablePath: process.env.CHROMIUM_EXECUTABLE ?? '/usr/bin/chromium',
    ignoreDefaultArgs: ['--hide-scrollbars'],
    args: ['--disable-features=OverlayScrollbar'],
  })
})
after(async () => { await browser?.close() })

async function withPackets(options, verify, agent = false) {
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce', ...options })
  const errors = []
  const blocked = []
  page.on('pageerror', error => errors.push(error.message))
  await page.routeWebSocket('**/*', socket => socket.close())
  await page.route('**/*', async route => {
    const request = route.request()
    const target = new URL(request.url())
    if (target.origin !== origin || /^\/(api|graphql)(\/|$)/.test(target.pathname)
      || (['fetch', 'xhr'].includes(request.resourceType()) && !target.pathname.startsWith('/src/'))) {
      blocked.push(target.href)
      return route.abort()
    }
    if (agent && request.isNavigationRequest()) {
      const response = await route.fetch()
      const html = await response.text()
      const body = html.replace(/src="\/src\/main\.tsx(?:\?[^"]*)?"/, 'src="/tests/kitchen-sink-agent.mjs"')
      assert.notEqual(body, html)
      return route.fulfill({ response, body })
    }
    return route.continue()
  })
  try {
    assert.equal((await page.goto(`${origin}/packets`)).status(), 200)
    await page.getByRole('heading', { name: 'Packets', level: 1 }).waitFor()
    await page.locator('[data-reception-id]').first().waitFor()
    await verify(page)
    assert.deepEqual(errors, [])
    assert.deepEqual(blocked, [])
  } finally { await page.close() }
}

const rows = page => page.locator('[data-reception-id]')
const filterRail = page => page.getByRole('region', { name: 'Packet filters', exact: true })
const filterDrawer = page => page.getByRole('dialog', { name: 'Packet filters', exact: true })
const filters = page => filterRail(page).or(filterDrawer(page))
const showFilters = page => page.getByRole('button', { name: 'Show filters', exact: true })
const hideFilters = page => page.getByRole('button', { name: 'Hide filters', exact: true })
const closeFilters = page => page.getByRole('button', { name: 'Close filters', exact: true }).or(hideFilters(page))
const inspector = page => page.getByRole('region', { name: 'Reception details', exact: true })
const resizeFilters = page => page.getByRole('separator', { name: 'Resize packet filters', exact: true })
const resizeDetails = page => page.getByRole('separator', { name: 'Resize reception details', exact: true })
const detailDrawer = page => page.getByRole('dialog', { name: 'Reception details', exact: true })
const showDetails = page => page.getByRole('button', { name: 'Show details', exact: true })
const resetFilters = page => page.getByRole('button', { name: 'Reset search and filters', exact: true })
const scroller = page => page.getByRole('region', { name: 'Reception list scroll area' })
const histogram = page => page.getByRole('figure', { name: /^All sample receptions over time/ })
const textFitsOnOneLine = locator => locator.evaluate(node => {
  const text = document.createRange()
  text.selectNodeContents(node)
  const [rect, extra] = [...text.getClientRects()]
  const box = node.getBoundingClientRect()
  return rect && !extra && rect.left >= box.left && rect.right <= box.right
})
async function verifyDrawerEdge(drawer, side, viewport) {
  await drawer.waitFor()
  await drawer.evaluate(node => Promise.allSettled(node.getAnimations().map(animation => animation.finished)))
  assert.equal(await drawer.getAttribute('data-side'), side)
  assert.equal(await drawer.getAttribute('aria-modal'), 'true')
  const box = await drawer.boundingBox()
  assert.ok(Math.abs(box.y) <= 1 && Math.abs(box.height - viewport.height) <= 1, 'Drawer fills the viewport vertically')
  assert.ok(side === 'left' ? Math.abs(box.x) <= 1 : Math.abs(box.x + box.width - viewport.width) <= 1, `Drawer anchors to the ${side} edge`)
  assert.ok(Math.abs(box.width - viewport.width) <= 1, 'Mobile drawers fill the viewport horizontally')
}
async function verifyFilterControls(page) {
  const search = page.getByRole('searchbox', { name: 'Search by packet code', exact: true })
  const toggle = showFilters(page).or(hideFilters(page))
  const chartToggle = page.getByRole('button', { name: 'Hide histogram', exact: true })
  assert.equal(await search.getAttribute('placeholder'), 'Search packet by code…')
  assert.equal(await toggle.count(), 1)
  for (const control of [search, toggle, chartToggle]) {
    assert.ok(await control.isVisible())
    await control.scrollIntoViewIfNeeded()
    assert.ok(await control.evaluate(node => {
      const box = node.getBoundingClientRect()
      return node.contains(document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2))
    }), 'Search and paired filter controls must be reachable within their scroll region')
  }
  assert.ok(await histogram(page).isVisible())
  assert.equal(await page.locator('.ks-traffic-hash-control .ks-traffic-filter-toggle').count(), 0)
  return { search }
}
async function noDocumentOverflow(page) {
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth && document.documentElement.scrollHeight <= innerHeight), 'Only workspace regions should scroll')
  const table = await scroller(page).boundingBox()
  const nav = page.getByRole('navigation', { name: 'Main navigation' })
  const fixed = await nav.evaluate(node => getComputedStyle(node).position === 'fixed')
  const footer = page.getByRole('contentinfo')
  const edge = fixed ? await nav.boundingBox() : await footer.boundingBox()
  assert.equal(await footer.isVisible(), !fixed, 'The credit bar is desktop-only')
  assert.ok(table.height > 40 && Math.abs(table.y + table.height - edge.y) <= 1, 'Receptions extend to the navigation or desktop credit bar')
  assert.ok(Math.abs(edge.y + edge.height - page.viewportSize().height) <= 1, 'The bottom bar is flush with the viewport')
}

test('the desktop credit bar stays compact and disappears at the bottom navigation breakpoint', async () => {
  for (const width of [1440, 1024, 1023, 390, 320]) {
    for (const fontSize of [16, 20]) {
      await withPackets({ viewport: { width, height: 900 }, isMobile: width < 1024, hasTouch: width < 1024 }, async page => {
        await page.evaluate(size => { document.documentElement.style.fontSize = `${size}px` }, fontSize)
        await noDocumentOverflow(page)
        if (width < 1024) return
        const footer = page.getByRole('contentinfo')
        assert.match(await footer.innerText(), /Pulsas\s*·\s*Atviras Tinklas/)
        const bounds = await footer.boundingBox()
        const scale = fontSize / 16
        assert.ok(Math.abs(bounds.height - 30 * scale) < 1, `Credit footer must be 30px at standard text size and scale with text; at ${width}px / ${fontSize}px text got ${bounds.height}px`)
        assert.ok(await footer.evaluate((node, size) => {
          const style = getComputedStyle(node)
          const box = node.getBoundingClientRect()
          const range = document.createRange()
          range.selectNodeContents(node)
          return parseFloat(style.fontSize) === size * 0.6875
            && [...range.getClientRects()].every(rect => rect.x >= box.x && rect.right <= box.right && rect.y >= box.y && rect.bottom <= box.bottom)
        }, fontSize), 'Footer typography must remain readable and fully contained')
      })
    }
  }
})

test('desktop packets fills the viewport and toggles its in-flow filter rail', async () => {
  await withPackets({}, async page => {
    await noDocumentOverflow(page)
    assert.ok(await page.getByRole('table', { name: 'Packet receptions' }).isVisible())
    assert.ok(await histogram(page).isVisible())
    assert.match(await page.getByRole('contentinfo').innerText(), /Pulsas\s*·\s*Atviras Tinklas/)
    assert.equal(await page.locator('.packets-page > header').count(), 0)
    assert.doesNotMatch(await page.getByRole('main').innerText(), /Fixture data.*No live connection/)
    assert.ok(await page.getByText('Sample receptions', { exact: true }).isVisible())
    const list = await scroller(page).boundingBox()
    assert.equal(await hideFilters(page).getAttribute('aria-expanded'), 'true')
    for (const label of ['Packet type', 'Scope', 'Observer', 'Region']) {
      assert.equal(await filterRail(page).getByRole('button', { name: label, exact: true }).getAttribute('aria-expanded'), 'true')
    }
    await hideFilters(page).press('Enter')
    await filters(page).waitFor({ state: 'hidden' })
    assert.ok(await showFilters(page).evaluate(node => node === document.activeElement))
    assert.ok((await scroller(page).boundingBox()).width > list.width)
    await showFilters(page).press('Enter')
    await filterRail(page).waitFor()
    assert.deepEqual(await scroller(page).boundingBox(), list)
    const loaded = page.getByRole('status').filter({ hasText: /^\d+ receptions loaded$/ })
    assert.equal(await loaded.innerText(), '32 receptions loaded')
    await scroller(page).evaluate(node => { node.scrollTop = node.scrollHeight })
    await loaded.filter({ hasText: /^64 receptions loaded$/ }).waitFor()
    await noDocumentOverflow(page)
  })
})

test('the compact overview keeps accessible names and uses a neutral histogram toggle', async () => {
  for (const colorScheme of ['light', 'dark']) {
    await withPackets({ colorScheme }, async page => {
      await verifyFilterControls(page)
      const visibleSearchLabel = page.locator('label').filter({ hasText: /^Search by packet code$/ })
      const visibleChartCaption = histogram(page).locator('figcaption')
      const visibleListHeading = page.getByRole('heading', { name: 'Packet receptions', exact: true })
      for (const label of [visibleSearchLabel, visibleChartCaption, visibleListHeading]) {
        const box = await label.boundingBox()
        assert.ok(!box || box.height <= 1, 'Removing visible labels must reclaim their layout space')
      }
      const color = locator => locator.evaluate(node => getComputedStyle(node).color)
      const neutral = await color(hideFilters(page))
      const hide = page.getByRole('button', { name: 'Hide histogram', exact: true })
      assert.equal(await color(hide), neutral)
      await hide.press('Enter')
      const show = page.getByRole('button', { name: 'Show histogram', exact: true })
      assert.equal(await color(show), neutral)
      assert.ok(await show.evaluate(node => node.matches(':focus-visible')), 'Keyboard focus is retained when hiding the histogram')
    })
  }
})

test('histogram hover does not expand or obscure the overview at a short desktop viewport', async () => {
  await withPackets({ viewport: { width: 1536, height: 420 }, colorScheme: 'dark' }, async page => {
    const overview = page.locator('.ks-traffic-overview')
    const bounds = () => overview.evaluate(node => ({
      width: node.clientWidth, height: node.clientHeight, scrollWidth: node.scrollWidth, scrollHeight: node.scrollHeight, scrollTop: node.scrollTop,
    }))
    const bins = overview.locator('[data-histogram-bucket]')
    const tooltip = page.locator('.time-histogram-inspect')
    const count = await bins.count()
    await bins.nth(Math.floor(count / 2)).scrollIntoViewIfNeeded()
    const before = await bounds()
    const historyBefore = await scroller(page).boundingBox()
    for (const index of [Math.floor(count / 2), 0, count - 1]) {
      await bins.nth(index).hover()
      await tooltip.waitFor({ timeout: 4000 })
      assert.deepEqual(await bounds(), before, 'Hover must not change overview scroll geometry')
      assert.deepEqual(await scroller(page).boundingBox(), historyBefore, 'Hover must not move the results')
      const popup = await tooltip.boundingBox()
      assert.ok(popup.y >= 0 && popup.y + popup.height <= historyBefore.y, 'The readout must stay above the results')
      assert.ok(popup.x >= 0 && popup.x + popup.width <= 1536, 'The readout must stay inside the viewport horizontally')
    }
    await page.mouse.move(0, 0)
    await tooltip.waitFor({ state: 'hidden' })
  })
})

test('packet code search, filters and reset compose without losing search or filter state', async () => {
  await withPackets({}, async page => {
    const search = page.getByRole('searchbox', { name: 'Search by packet code', exact: true })
    const reset = resetFilters(page)
    assert.equal(await reset.count(), 0)
    await search.fill('a41000')
    assert.equal(await reset.innerText(), 'Reset')
    await page.waitForFunction(() => document.querySelectorAll('[data-reception-id]').length === 2)
    assert.ok((await rows(page).locator('.packet-reception-code').allTextContents()).every(code => code === 'A41000'))
    assert.equal(await rows(page).first().locator('.packet-reception-code').innerText(), 'A41000')
    await page.getByRole('button', { name: 'Clear packet code search', exact: true }).click()
    assert.equal(await search.inputValue(), '')
    assert.ok(await search.evaluate(node => node === document.activeElement))
    assert.equal(await reset.count(), 0)
    const type = filters(page).getByRole('checkbox', { name: 'Text', exact: true })
    await type.focus()
    await page.keyboard.press('Space')
    assert.equal(await type.getAttribute('aria-checked'), 'true')
    await closeFilters(page).click()
    await filters(page).waitFor({ state: 'hidden' })
    assert.ok((await rows(page).locator('[data-packet-type]').evaluateAll(nodes => nodes.map(node => node.dataset.packetType))).every(value => value === '0x02'))
    assert.ok(await page.getByText('1 active filter', { exact: true }).isVisible())
    assert.ok(await reset.isVisible(), 'A filter alone makes Reset available')
    await search.fill('not-a-code')
    assert.ok(await page.getByText('No receptions match the current filters.', { exact: true }).isVisible())
    await reset.press('Enter')
    assert.equal(await reset.count(), 0)
    assert.equal(await search.inputValue(), '')
    assert.ok(await showFilters(page).evaluate(node => node === document.activeElement))
    await page.keyboard.press('Enter')
    assert.equal(await type.getAttribute('aria-checked'), 'false')
    await noDocumentOverflow(page)
  })
})

test('histogram can be hidden and restored without clearing the arrival range or search', async () => {
  for (const width of [1440, 390]) {
    await withPackets({ viewport: { width, height: 900 }, isMobile: width < 768, hasTouch: width < 768 }, async page => {
      const { search } = await verifyFilterControls(page)
      await search.fill('a41000')
      if (width < 768) await showFilters(page).press('Enter')
      await filters(page).getByRole('button', { name: 'Edit arrival time' }).click()
      const editor = page.getByRole('dialog', { name: 'Arrival time', exact: true })
      await editor.getByLabel('From', { exact: true }).fill('2026-11-19 16:00')
      await editor.getByLabel('To', { exact: true }).fill('2026-11-19 16:15')
      await editor.getByRole('button', { name: 'Apply range' }).click()
      await editor.waitFor({ state: 'hidden' })
      await closeFilters(page).click()
      await filters(page).waitFor({ state: 'hidden' })
      const applied = page.locator('.time-histogram-brush[data-applied]')
      assert.ok(await applied.isVisible())
      const before = await scroller(page).boundingBox()
      const matches = await rows(page).evaluateAll(nodes => nodes.map(node => node.dataset.receptionId))
      assert.ok(matches.length > 0)
      await page.getByRole('button', { name: 'Hide histogram', exact: true }).click()
      await histogram(page).waitFor({ state: 'hidden' })
      const show = page.getByRole('button', { name: 'Show histogram', exact: true })
      assert.ok(await show.evaluate(node => node === document.activeElement))
      assert.ok((await scroller(page).boundingBox()).height > before.height)
      assert.equal(await search.inputValue(), 'a41000')
      assert.deepEqual(await rows(page).evaluateAll(nodes => nodes.map(node => node.dataset.receptionId)), matches)
      await show.press('Space')
      await histogram(page).waitFor()
      assert.ok(await applied.isVisible())
    })
  }
})

test('arrival editor validates and applies a range; histogram zoom shares the filter', async () => {
  await withPackets({}, async page => {
    await page.getByRole('button', { name: 'Edit arrival time' }).click()
    const editor = page.getByRole('dialog', { name: 'Arrival time', exact: true })
    await editor.getByRole('button', { name: 'Apply range', exact: true }).click()
    assert.equal(await editor.getByLabel('From', { exact: true }).getAttribute('aria-invalid'), 'true')
    assert.ok(await editor.getByLabel('From', { exact: true }).evaluate(node => node === document.activeElement))
    await editor.getByLabel('From', { exact: true }).fill('2026-11-19 16:14:43')
    await editor.getByLabel('To', { exact: true }).fill('2026-11-19 16:15')
    await editor.getByRole('button', { name: 'Apply range', exact: true }).click()
    assert.equal(await rows(page).count(), 1)
    assert.equal(await rows(page).first().locator('time').getAttribute('datetime'), '2026-11-19T14:14:43.928Z')
    const search = page.getByRole('searchbox', { name: 'Search by packet code' })
    const advert = filters(page).getByRole('checkbox', { name: 'Advert', exact: true })
    await search.fill('a41000')
    await advert.click()
    await page.getByRole('button', { name: 'Clear arrival time' }).click()
    assert.equal(await search.inputValue(), 'a41000')
    assert.equal(await advert.getAttribute('aria-checked'), 'true')
    assert.equal(await rows(page).count(), 2, 'Clearing arrival time restores matches without resetting other filters')
    assert.equal(await page.locator('.time-histogram-brush[data-applied]').count(), 0)
    assert.equal(await editor.isVisible(), false)
    await resetFilters(page).click()
    await closeFilters(page).click()
    await page.locator('[data-histogram-bucket]').nth(1).click()
    await page.getByRole('button', { name: 'Zoom', exact: true }).click()
    assert.ok(await page.locator('.time-histogram-brush[data-applied]').isVisible())
    await resetFilters(page).click()
    assert.equal(await page.locator('.time-histogram-brush[data-applied]').count(), 0)
    assert.equal(await resetFilters(page).count(), 0)
    const bins = page.locator('[data-histogram-bucket]')
    const start = await bins.nth(1).boundingBox()
    const end = await bins.nth(4).boundingBox()
    await page.mouse.move(start.x + start.width / 2, start.y + start.height / 2)
    await page.mouse.down()
    await page.mouse.move(end.x + end.width / 2, end.y + end.height / 2, { steps: 4 })
    await page.mouse.up()
    await page.getByRole('button', { name: 'Zoom', exact: true }).click()
    assert.ok(await page.locator('.time-histogram-brush[data-applied]').isVisible())
    const range = page.getByRole('status', { name: 'Active time range' }).locator('time')
    assert.deepEqual(await range.evaluateAll(nodes => nodes.map(node => node.dateTime)), ['2026-11-19T14:15:00.000Z', '2026-11-19T15:15:00.000Z'])
  })
})

test('arrival field uses compact endpoint rows and reserves a separate clear slot', async () => {
  for (const [width, fontSize] of [[1440, 16], [1024, 16], [390, 16], [320, 24], [1440, 24]]) {
    await withPackets({ viewport: { width, height: 900 }, isMobile: width < 1024, hasTouch: width < 1024 }, async page => {
      await page.evaluate(size => { document.documentElement.style.fontSize = `${size}px` }, fontSize)
      if (width < 1024) await showFilters(page).click()
      if (width === 1024) await resizeFilters(page).press('Home')
      const field = filters(page).locator('.ks-arrival-field')
      const edit = field.getByRole('button', { name: 'Edit arrival time', exact: true })
      const clear = field.getByRole('button', { name: 'Clear arrival time', exact: true })
      const calendarIcon = edit.locator('svg[aria-hidden="true"]')
      const next = filters(page).getByRole('button', { name: 'Packet type', exact: true })
      await field.scrollIntoViewIfNeeded()
      const geometry = async () => {
        const fieldBox = await field.boundingBox()
        return {
          field: { width: fieldBox.width, height: fieldBox.height },
          trigger: await edit.evaluate(node => ({ width: node.getBoundingClientRect().width, height: node.getBoundingClientRect().height })),
          nextOffset: (await next.boundingBox()).y - fieldBox.y,
        }
      }
      assert.equal(await clear.isVisible(), false)
      assert.ok(await calendarIcon.isVisible(), 'The edit action has a visible calendar instead of a dropdown arrow')
      const empty = await geometry()
      await field.getByText('All times', { exact: true }).click()
      const editor = page.getByRole('dialog', { name: 'Arrival time', exact: true })
      await editor.getByLabel('From', { exact: true }).fill('2026-11-19 16:14:43')
      await editor.getByLabel('To', { exact: true }).fill('2026-11-20 18:15:59')
      await editor.getByRole('button', { name: 'Apply range', exact: true }).click()
      await editor.waitFor({ state: 'hidden' })
      await page.mouse.move(0, 0)
      assert.ok(await clear.isVisible(), 'An applied range exposes the clear button without hover')
      const editIconBox = await calendarIcon.boundingBox()
      const clearBox = await clear.boundingBox()
      const clearIconBox = await clear.locator('svg').boundingBox()
      assert.ok(editIconBox.x + editIconBox.width <= clearBox.x, 'The calendar and clear actions must not overlap')
      assert.ok(Math.abs(editIconBox.y + editIconBox.height / 2 - clearIconBox.y - clearIconBox.height / 2) <= 1,
        'The clear and calendar icons line up vertically')
      assert.ok(await clear.evaluate(button => [button, ...button.querySelectorAll('span')].every(node => {
        const style = getComputedStyle(node)
        return style.backgroundColor === 'rgba(0, 0, 0, 0)' && style.borderTopWidth === '0px' && style.boxShadow === 'none'
      })), 'The clear icon has no button chrome at rest')
      if (width < 1024) assert.ok(clearBox.width >= 44 && clearBox.height >= 44, 'The clear button has a full touch target')
      const applied = await geometry()
      if (width >= 1024) {
        assert.equal(applied.field.width, empty.field.width)
        assert.ok(applied.field.height > empty.field.height, 'The desktop field expands only when a range is applied')
      } else {
        assert.deepEqual(applied, empty, `Selection must preserve mobile geometry at ${width}px / ${fontSize}px text`)
      }
      assert.ok(await edit.evaluate(node => node === document.activeElement))
      assert.deepEqual(await field.locator('time').evaluateAll(nodes => nodes.map(node => node.getAttribute('datetime'))), ['2026-11-19T14:14:43.000Z', '2026-11-20T16:15:59.000Z'])
      assert.match(await edit.innerText(), /16:14:43/)
      assert.match(await edit.innerText(), /18:15:59/)
      assert.match(await edit.innerText(), /Vilnius/)
      for (const label of ['From', 'To']) {
        assert.ok(await textFitsOnOneLine(field.getByText(label, { exact: true })), `${label} stays on one line`)
      }
      const endpointLayout = await field.locator('time').evaluateAll(nodes => nodes.map(node => {
        const [date, time] = [...node.children].map(child => child.getBoundingClientRect())
        const gap = parseFloat(getComputedStyle(node).columnGap)
        return { fits: date.width + gap + time.width <= node.clientWidth, inline: Math.abs(date.y - time.y) < 1 }
      }))
      for (const endpoint of endpointLayout) assert.equal(endpoint.inline, endpoint.fits, 'Date and time should share a row whenever they fit')
      if (fontSize === 16 && width !== 1024) assert.ok(endpointLayout.every(endpoint => endpoint.inline), 'Standard sidebar and mobile must show one row per endpoint')
      assert.equal(await field.locator('button button, button a, button input').count(), 0)
      assert.ok(await field.evaluate(node => node.scrollWidth <= node.clientWidth), 'The range must fit the field')
      assert.ok(await field.locator('time > span').evaluateAll(nodes => nodes.every(node => {
        const range = document.createRange()
        range.selectNodeContents(node)
        const boxes = [...range.getClientRects()]
        const field = node.closest('.ks-arrival-field').getBoundingClientRect()
        return boxes.length === 1 && boxes[0].left >= field.left && boxes[0].right <= field.right
      })), 'Date and time tokens must remain whole and visible')
      await page.keyboard.press('Tab')
      assert.ok(await clear.evaluate(node => node === document.activeElement))
      await page.keyboard.press('Space')
      assert.deepEqual(await geometry(), empty, `Clearing must preserve geometry at ${width}px / ${fontSize}px text`)
      assert.ok(await edit.evaluate(node => node === document.activeElement))
      assert.equal(await clear.isVisible(), false)
      assert.match(await edit.innerText(), /All times/)
      await edit.press('Enter')
      await editor.getByLabel('From', { exact: true }).fill('2026-11-03 00:00')
      await editor.getByLabel('To', { exact: true }).fill('2026-11-29 23:59:59')
      await editor.getByRole('button', { name: 'Apply range', exact: true }).click()
      await editor.waitFor({ state: 'hidden' })
      assert.deepEqual(await geometry(), applied, 'Mixed minute/second precision must not change the applied field height')
      await field.getByText('23:59:59', { exact: true }).click()
      await editor.waitFor()
      await page.keyboard.press('Escape')
      await editor.waitFor({ state: 'hidden' })
      if (width < 1024) await clear.tap()
      else await clear.click()
      assert.deepEqual(await geometry(), empty)
      await edit.press('Space')
      await editor.waitFor()
      await page.keyboard.press('Escape')
      await editor.waitFor({ state: 'hidden' })
      assert.ok(await edit.evaluate(node => node === document.activeElement))
      await closeFilters(page).click()
      await noDocumentOverflow(page)
    })
  }
})

test('desktop reception details opens an inline inspector, browses, and restores focus to its opener', async () => {
  await withPackets({}, async page => {
    const first = rows(page).first()
    await first.locator('td').first().click()
    const details = inspector(page)
    await details.waitFor()
    const timestamp = details.locator('time')
    const initial = await timestamp.getAttribute('datetime')
    await page.keyboard.press('ArrowDown')
    assert.notEqual(await timestamp.getAttribute('datetime'), initial)
    await details.getByRole('button', { name: 'Previous', exact: true }).click()
    assert.equal(await timestamp.getAttribute('datetime'), initial)
    const code = details.locator('dd code').first()
    await code.dblclick()
    assert.equal(await page.evaluate(() => window.getSelection().toString()), await code.innerText(), 'The details overview text is selectable')
    await details.getByRole('button', { name: 'Close reception details' }).click()
    await details.waitFor({ state: 'hidden' })
    assert.ok(await first.evaluate(node => node === document.activeElement))
    await page.keyboard.press('Space')
    await details.waitFor()
    await page.keyboard.press('Escape')
    await details.waitFor({ state: 'hidden' })
  })
})

test('desktop packet row opens details from any cell, including text and badges', async () => {
  await withPackets({}, async page => {
    const row = rows(page).first()
    const details = inspector(page)
    const cells = row.getByRole('cell')
    assert.equal(await cells.count(), 6)
    for (const cell of await cells.all()) {
      await cell.locator(':scope > *').first().click({ timeout: 4000 })
      await details.waitFor({ timeout: 4000 })
      await details.getByRole('button', { name: 'Close reception details' }).click()
      await details.waitFor({ state: 'hidden' })
    }
  })
})

test('mobile light/dark and enlarged text keep search, filters, details and navigation usable', async () => {
  for (const width of [320, 390]) for (const fontSize of [16, 24]) for (const theme of ['light', 'dark']) {
    await withPackets({ viewport: { width, height: 900 }, isMobile: true, hasTouch: true, colorScheme: theme }, async page => {
      await page.evaluate(size => { document.documentElement.style.fontSize = `${size}px` }, fontSize)
      await noDocumentOverflow(page)
      assert.equal(await page.getByRole('table', { name: 'Packet receptions' }).count(), 0)
      assert.ok(await scroller(page).evaluate(node => node.scrollWidth <= node.clientWidth), 'Mobile reception cards must not scroll sideways')
      await verifyFilterControls(page)
      assert.equal(await page.locator('html').getAttribute('data-theme'), theme)
      await showFilters(page).tap()
      await verifyDrawerEdge(filterDrawer(page), 'left', page.viewportSize())
      const region = filterDrawer(page)
      const edit = region.getByRole('button', { name: 'Edit arrival time' })
      await edit.tap()
      const editor = page.getByRole('dialog', { name: 'Arrival time', exact: true })
      await editor.waitFor()
      await editor.getByRole('button', { name: 'Cancel', exact: true }).tap()
      await editor.waitFor({ state: 'hidden' })
      assert.ok(await edit.evaluate(node => node === document.activeElement))
      await closeFilters(page).tap()
      await region.waitFor({ state: 'hidden' })
      const opener = rows(page).first()
      await opener.scrollIntoViewIfNeeded()
      await opener.press('Enter')
      const drawer = detailDrawer(page)
      await verifyDrawerEdge(drawer, 'right', page.viewportSize())
      const previous = await drawer.locator('time').getAttribute('datetime')
      await drawer.getByRole('button', { name: 'Next', exact: true }).tap()
      assert.notEqual(await drawer.locator('time').getAttribute('datetime'), previous)
      await drawer.getByRole('button', { name: 'Previous', exact: true }).tap()
      assert.equal(await drawer.locator('time').getAttribute('datetime'), previous)
      await drawer.getByRole('button', { name: 'Close reception details', exact: true }).tap()
      await drawer.waitFor({ state: 'hidden' })
      assert.ok(await opener.evaluate(node => node === document.activeElement), `Drawer restores its opener at ${width}px / ${fontSize}px / ${theme}`)
      assert.ok(await page.getByRole('navigation', { name: 'Main navigation' }).isVisible())
      await noDocumentOverflow(page)
    })
  }
})

test('desktop side panels coexist and reserve space to either side of the table', async () => {
  for (const width of [1024, 1440]) {
    await withPackets({ viewport: { width, height: 820 } }, async page => {
      await filterRail(page).waitFor()
      const listWithRail = await scroller(page).boundingBox()
      await rows(page).first().press('Enter')
      await inspector(page).waitFor()
      const [left, center, right] = await Promise.all([filterRail(page), scroller(page), inspector(page)].map(region => region.boundingBox()))
      assert.ok(left.x + left.width <= center.x + 1)
      assert.ok(center.x + center.width <= right.x + 1)
      assert.ok(center.width < listWithRail.width, 'Opening details must narrow the list')
      assert.equal(await page.getByRole('dialog').count(), 0)
      await noDocumentOverflow(page)
      await hideFilters(page).click()
      assert.ok((await scroller(page).boundingBox()).width > center.width)
      assert.ok(await inspector(page).isVisible())
      await showFilters(page).click()
      assert.deepEqual(await scroller(page).boundingBox(), center)
      await inspector(page).getByRole('button', { name: 'Close reception details' }).click()
      assert.deepEqual(await scroller(page).boundingBox(), listWithRail)
      assert.equal(await showDetails(page).count(), 0)
      await noDocumentOverflow(page)
    })
  }
})

test('desktop splitter hover, focus, and drag start keep workspace geometry stable', async () => {
  await withPackets({ viewport: { width: 1200, height: 780 }, colorScheme: 'dark' }, async page => {
    await rows(page).first().press('Enter')
    const left = resizeFilters(page)
    const right = resizeDetails(page)
    const bounds = () => Promise.all([left, right, filterRail(page), scroller(page), inspector(page)].map(item => item.boundingBox()))
    await right.waitFor()
    await page.mouse.move(0, 0)
    const idle = await bounds()
    for (const handle of [left, right]) {
      await handle.hover()
      assert.notEqual(await handle.getAttribute('data-hovering'), null)
      assert.deepEqual(await bounds(), idle, 'Hover must not shift the divider or panes')
      await page.mouse.down()
      assert.notEqual(await handle.getAttribute('data-dragging'), null)
      assert.deepEqual(await bounds(), idle, 'Starting to drag must not shift anything before the pointer moves')
      await page.mouse.up()
      await page.mouse.move(0, 0)
      await handle.focus()
      await page.keyboard.press('Tab')
      await page.keyboard.press('Shift+Tab')
      assert.ok(await handle.evaluate(node => node.matches(':focus-visible')))
      assert.deepEqual(await bounds(), idle, 'Focusing the divider must not shift the layout')
    }
  })
})

test('desktop splitters resize the two side panels independently and remember their widths when reopened', async () => {
  await withPackets({}, async page => {
    const rail = filterRail(page)
    const details = inspector(page)
    const left = resizeFilters(page)
    const right = resizeDetails(page)
    const width = async locator => (await locator.boundingBox()).width
    const drag = async (handle, delta) => {
      const { x, y, width, height } = await handle.boundingBox()
      const startX = x + width / 2
      const startY = y + height / 2
      await page.mouse.move(startX, startY)
      await page.mouse.down()
      await page.mouse.move(startX + delta, startY, { steps: 6 })
      await page.mouse.up()
    }

    await left.waitFor()
    assert.equal(await right.count(), 0)
    const row = rows(page).first()
    await row.press('Enter')
    await right.waitFor()
    const initialRail = await width(rail)
    const initialDetails = await width(details)
    const initialCenter = await width(scroller(page))
    const originalList = await scroller(page).elementHandle()

    await drag(left, 60)
    const resizedRail = await width(rail)
    assert.ok(resizedRail > initialRail + 20, 'Dragging right widens the filters')
    assert.ok(Math.abs(await width(details) - initialDetails) <= 1, 'Dragging filters leaves details in place')

    await drag(right, -45)
    const draggedDetails = await width(details)
    assert.ok(draggedDetails > initialDetails + 20, 'Dragging left widens details')
    await right.press('ArrowRight')
    const resizedDetails = await width(details)
    assert.ok(resizedDetails < draggedDetails, 'Moving the details separator right narrows details')
    assert.ok(Math.abs(await width(rail) - resizedRail) <= 1, 'Resizing details leaves filters in place')
    assert.ok(await width(scroller(page)) < initialCenter)

    await hideFilters(page).click()
    await left.waitFor({ state: 'hidden' })
    await showFilters(page).click()
    await left.waitFor()
    assert.ok(Math.abs(await width(rail) - resizedRail) <= 1)

    await details.getByRole('button', { name: 'Close reception details' }).click()
    await right.waitFor({ state: 'hidden' })
    await row.press('Enter')
    await right.waitFor()
    assert.ok(Math.abs(await width(details) - resizedDetails) <= 1)
    assert.ok(Math.abs(await width(rail) - resizedRail) <= 1)
    assert.ok(await originalList.evaluate(node => node.isConnected), 'Toggling panels must not remount the reception list')
    await noDocumentOverflow(page)
  })
})

test('desktop splitter limits leave space for the reception table at the desktop breakpoint', async () => {
  await withPackets({ viewport: { width: 1920, height: 900 } }, async page => {
    await rows(page).first().press('Enter')
    const left = resizeFilters(page)
    const right = resizeDetails(page)
    const widths = () => Promise.all([filterRail(page), scroller(page), inspector(page)].map(async panel => (await panel.boundingBox()).width))
    const defaults = await widths()
    await left.press('End')
    await right.press('Home')
    const expanded = await widths()
    assert.ok(expanded[0] > defaults[0] && expanded[2] > defaults[2], 'Both panels can grow to their limits')
    await left.press('Shift+ArrowRight')
    await right.press('Shift+ArrowLeft')
    assert.deepEqual(await widths(), expanded, 'Each separator stops at its maximum side-panel width')

    await page.setViewportSize({ width: 1024, height: 820 })
    await page.waitForFunction(({ rail, max }) => rail.getBoundingClientRect().width < max,
      { rail: await filterRail(page).elementHandle(), max: expanded[0] }, { timeout: 4000 })
    const [filtersWidth, tableWidth, detailsWidth] = await widths()
    assert.ok(filtersWidth < expanded[0] && detailsWidth < expanded[2], 'Both panels fit at the smaller desktop width')
    assert.ok(tableWidth >= 34 * 16 - 1, `The table keeps useful space even at the limits (got ${tableWidth}px)`)
    await noDocumentOverflow(page)

    await page.setViewportSize({ width: 1920, height: 900 })
    await page.waitForFunction(({ rail, max }) => Math.abs(rail.getBoundingClientRect().width - max) <= 1,
      { rail: await filterRail(page).elementHandle(), max: expanded[0] }, { timeout: 4000 })
    assert.deepEqual(await widths(), expanded, 'The smaller viewport does not replace the chosen widths')

    await inspector(page).getByRole('button', { name: 'Close reception details' }).click()
    await left.focus()
    await page.setViewportSize({ width: 390, height: 844 })
    await showFilters(page).and(page.locator(':focus')).waitFor({ timeout: 4000 })
    assert.equal(await left.count(), 0)
    assert.equal(await right.count(), 0)
  })
})

test('medium desktop keeps packet type labels and the table readable with classic scrollbars', async () => {
  await withPackets({ viewport: { width: 1200, height: 780 }, colorScheme: 'dark' }, async page => {
    const rail = filterRail(page)
    const types = rail.getByRole('group', { name: 'Packet type options' })
    const typeList = types.locator('.ks-searchable-multi-select-scroll')
    assert.ok(await typeList.evaluate(node => node.scrollHeight <= node.clientHeight), 'The short list must not have its own vertical scrollbar')
    for (const label of ['Group text', 'Unavailable']) {
      assert.ok(await textFitsOnOneLine(types.getByText(label, { exact: true })), `${label} fits without breaking`)
    }
    const arrival = await rail.getByRole('button', { name: 'Edit arrival time' }).boundingBox()
    assert.ok(arrival.height <= 72, `All times should not reserve a large empty area (got ${arrival.height}px)`)

    await rows(page).first().press('Enter')
    await inspector(page).waitFor()
    const summary = await page.getByRole('columnheader', { name: 'Summary' }).boundingBox()
    assert.ok(summary.width >= 220, `Summary should retain useful space with both panels open (got ${summary.width}px)`)
    assert.ok(await scroller(page).evaluate(node => node.scrollWidth <= node.clientWidth + 1))
    for (const fontSize of ['16px', '24px']) {
      await page.evaluate(size => { document.documentElement.style.fontSize = size }, fontSize)
      for (const header of await page.getByRole('columnheader').all()) {
        assert.ok(await textFitsOnOneLine(header), `${await header.innerText()} fits at ${fontSize} text`)
      }
    }
    await noDocumentOverflow(page)
  })
})

test('drawers fill the viewport just below the desktop breakpoint', async () => {
  await withPackets({ viewport: { width: 1023, height: 820 }, reducedMotion: 'no-preference' }, async page => {
    await showFilters(page).click()
    await verifyDrawerEdge(filterDrawer(page), 'left', page.viewportSize())
    await closeFilters(page).click()
    await filterDrawer(page).waitFor({ state: 'hidden' })
    await rows(page).first().press('Enter')
    const drawer = detailDrawer(page)
    await verifyDrawerEdge(drawer, 'right', page.viewportSize())
    await drawer.getByRole('button', { name: 'Close reception details' }).click()
    await drawer.waitFor({ state: 'hidden' })
    await noDocumentOverflow(page)
  })
})

test('mobile cards show packet search matches and can browse older receptions', async () => {
  await withPackets({ viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true }, async page => {
    const search = page.getByRole('searchbox', { name: 'Search by packet code' })
    await search.fill('41000')
    assert.ok(await scroller(page).getByRole('list').isVisible())
    assert.equal(await rows(page).count(), 2)
    for (const card of await rows(page).all()) assert.match(await card.innerText(), /A41000/)
    await rows(page).first().tap()
    const drawer = detailDrawer(page)
    await drawer.waitFor()
    await drawer.getByRole('button', { name: 'Close reception details' }).tap()
    await drawer.waitFor({ state: 'hidden', timeout: 4000 })
    await search.tap()
    await search.fill('not-a-code')
    const empty = page.getByText('No receptions match the current filters.', { exact: true })
    await empty.waitFor()
    await resetFilters(page).tap()
    await empty.waitFor({ state: 'hidden', timeout: 4000 })
    assert.equal(await search.inputValue(), '')
    assert.equal(await resetFilters(page).count(), 0)
    const older = page.getByRole('button', { name: 'Load older receptions' })
    await older.focus()
    await older.press('Enter')
    await page.getByText(/64 receptions loaded/).waitFor()
    await scroller(page).focus()
    await scroller(page).evaluate(node => { node.scrollTop = node.scrollHeight })
    await page.getByText(/96 receptions loaded/).waitFor()
  })
})

test('mobile reception cards show the same transport and region as the desktop table', async () => {
  await withPackets({}, async page => {
    const scoped = rows(page).filter({ has: page.getByText('#baltics', { exact: true }) }).first()
    const id = await scoped.getAttribute('data-reception-id')
    const cells = scoped.getByRole('cell')
    const transport = await cells.nth(2).innerText()
    const region = await cells.nth(4).innerText()
    await page.setViewportSize({ width: 390, height: 844 })
    const card = page.getByRole('button', { name: /^View reception details for / }).and(page.locator(`[data-reception-id="${id}"]`))
    await card.waitFor({ timeout: 4000 })
    assert.ok((await card.innerText()).replace(/\s+/g, ' ').includes(transport.trim().replace(/\s+/g, ' ')))
    assert.ok(await card.getByText(region, { exact: true }).isVisible())
    assert.ok(await card.getByText('T·Direct', { exact: true }).isVisible())
    assert.ok(await card.getByText('#baltics', { exact: true }).isVisible())
    assert.equal(await card.locator('button, a, input, [tabindex="0"]').count(), 0, 'The card is one action')
  })
})

test('resizing between desktop panels and mobile drawers preserves filters, search, range, and selection', async () => {
  await withPackets({}, async page => {
    const table = page.getByRole('table', { name: 'Packet receptions' })
    const search = page.getByRole('searchbox', { name: 'Search by packet code' })
    await filterRail(page).getByRole('checkbox', { name: 'Advert', exact: true }).click()
    await filterRail(page).getByRole('button', { name: 'Edit arrival time' }).click()
    const editor = page.getByRole('dialog', { name: 'Arrival time', exact: true })
    await editor.getByLabel('From', { exact: true }).fill('2026-11-19 16:00')
    await editor.getByLabel('To', { exact: true }).fill('2026-11-19 16:15')
    await editor.getByRole('button', { name: 'Apply range' }).click()
    await editor.waitFor({ state: 'hidden' })
    await search.fill('a41000')
    assert.equal(await rows(page).count(), 2)
    await rows(page).first().press('Enter')
    const selected = await inspector(page).locator('time').getAttribute('datetime')
    const rails = [filterRail(page), inspector(page)]
    const widths = () => Promise.all(rails.map(async panel => (await panel.boundingBox()).width))
    const defaults = await widths()
    await resizeFilters(page).press('ArrowRight')
    await resizeDetails(page).press('ArrowLeft')
    const custom = await widths()
    assert.ok(custom.every((width, index) => width > defaults[index]))
    await inspector(page).getByRole('button', { name: 'Close reception details' }).focus()
    await page.setViewportSize({ width: 390, height: 844 })
    await table.waitFor({ state: 'hidden' })
    const drawer = detailDrawer(page)
    await verifyDrawerEdge(drawer, 'right', page.viewportSize())
    assert.equal(await resizeFilters(page).count(), 0)
    assert.equal(await resizeDetails(page).count(), 0)
    assert.equal(await drawer.locator('time').getAttribute('datetime'), selected)
    assert.ok(await drawer.evaluate(node => node.contains(document.activeElement)))
    await drawer.getByRole('button', { name: 'Close reception details' }).focus()
    await page.setViewportSize({ width: 1440, height: 900 })
    await table.waitFor()
    await resizeDetails(page).waitFor()
    assert.ok((await widths()).every((width, index) => Math.abs(width - custom[index]) <= 1), 'Desktop widths survive the mobile layout')
    assert.equal(await drawer.count(), 0)
    assert.equal(await inspector(page).locator('time').getAttribute('datetime'), selected)
    assert.ok(await inspector(page).evaluate(node => node.contains(document.activeElement)))
    assert.equal(await search.inputValue(), 'a41000')
    assert.equal(await rows(page).count(), 2)
    assert.equal(await filterRail(page).getByRole('checkbox', { name: 'Advert', exact: true }).getAttribute('aria-checked'), 'true')
    assert.ok(await page.locator('.time-histogram-brush[data-applied]').isVisible())
  })
})

test('resizing an open filters drawer returns focus to the desktop filter rail without opening a mobile modal on resize back', async () => {
  await withPackets({ viewport: { width: 390, height: 844 } }, async page => {
    await showFilters(page).press('Enter')
    const drawer = filterDrawer(page)
    const advert = drawer.getByRole('checkbox', { name: 'Advert', exact: true })
    await advert.press('Space')
    assert.equal(await advert.getAttribute('aria-checked'), 'true')
    await page.setViewportSize({ width: 1440, height: 900 })
    const rail = filterRail(page)
    await rail.waitFor()
    assert.equal(await drawer.count(), 0)
    assert.equal(await rail.getByRole('checkbox', { name: 'Advert', exact: true }).getAttribute('aria-checked'), 'true')
    assert.ok(await rail.evaluate(node => node.contains(document.activeElement)))
    await page.setViewportSize({ width: 390, height: 844 })
    await showFilters(page).waitFor()
    assert.equal(await drawer.count(), 0)
    await showFilters(page).and(page.locator(':focus')).waitFor({ timeout: 4000 })
  })
})

test('SDK agents can search, open and reopen a reception on mobile', async () => {
  await withPackets({ viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true }, async page => {
    const reopen = showDetails(page)
    assert.equal(await reopen.count(), 0)
    const result = await page.evaluate(async () => {
      const { agent } = await import('/tests/kitchen-sink-agent.mjs')
      const search = await agent.act({ steps: [{ ref: 'Search by packet code', action: 'setValue', args: ['a41000'] }] })
      if (!search.ok) return search
      const card = agent.snapshot().find(entry => !entry.offPage && entry.component === 'button' && entry.label?.includes('A41000'))
      if (!card) throw new Error('No matching reception card in SDK snapshot')
      return agent.act({ steps: [{ ref: card.ref, action: 'press' }] })
    })
    assert.equal(result.ok, true, result.error?.message)
    const drawer = detailDrawer(page)
    await drawer.waitFor()
    assert.ok(await drawer.getByText('A41000', { exact: true }).isVisible())
    const close = drawer.getByRole('button', { name: 'Close reception details' })
    await close.click()
    await drawer.waitFor({ state: 'hidden' })
    await reopen.waitFor()
    assert.equal(await reopen.getAttribute('aria-haspopup'), 'dialog')
    assert.equal(await reopen.locator('svg[aria-hidden="true"]').count(), 1)
    for (const width of [390, 320]) {
      await page.setViewportSize({ width, height: 844 })
      const search = await page.getByRole('searchbox', { name: 'Search by packet code' }).boundingBox()
      const action = await reopen.boundingBox()
      assert.ok(action.x >= search.x)
      assert.ok(Math.abs(action.x + action.width - search.x - search.width) <= 2, `Show details aligns to the right at ${width}px`)
    }
    const reopened = await page.evaluate(async () => {
      const { agent } = await import('/tests/kitchen-sink-agent.mjs')
      return agent.act({ steps: [{ ref: 'Show details', action: 'press' }] })
    })
    assert.equal(reopened.ok, true, reopened.error?.message)
    await drawer.waitFor()
    assert.ok(await drawer.getByText('A41000', { exact: true }).isVisible())
    await close.click()
    await drawer.waitFor({ state: 'hidden' })
    await reopen.and(page.locator(':focus')).waitFor({ timeout: 4000 })
  }, true)
})

test('SDK agent discovers named packets controls and changes search, filters and arrival time', async () => {
  await withPackets({}, async page => {
    const snapshot = await page.evaluate(async () => {
      const { agent } = await import('/tests/kitchen-sink-agent.mjs')
      return agent.snapshot().filter(entry => !entry.offPage && entry.component !== 'more')
    })
    for (const entry of snapshot) assert.ok(entry.label, `${entry.component} ${entry.ref} has no name`)
    for (const label of ['Search by packet code', 'Hide filters', 'Hide histogram']) {
      assert.ok(snapshot.some(entry => entry.label === label), `${label} missing from SDK snapshot`)
    }
    assert.ok(!snapshot.some(entry => entry.label === 'Reset search and filters'))
    const act = async steps => {
      const result = await page.evaluate(async steps => {
        const { agent } = await import('/tests/kitchen-sink-agent.mjs')
        return agent.act({ steps })
      }, steps)
      assert.equal(result.ok, true, result.error?.message)
    }
    await act([{ ref: 'Search by packet code', action: 'setValue', args: ['a41000'] }])
    assert.equal(await rows(page).count(), 2)
    assert.ok((await rows(page).locator('.packet-reception-code').allTextContents()).every(code => code === 'A41000'))
    await act([{ ref: 'Search by packet code', action: 'clear' }, { ref: 'Hide histogram', action: 'press' }])
    await histogram(page).waitFor({ state: 'hidden' })
    await act([{ ref: 'Show histogram', action: 'press' }])
    await filterRail(page).waitFor()
    await act([{ ref: 'Edit arrival time', action: 'press' },
      { ref: 'From', action: 'setValue', args: ['2026-11-19 16:14:43'] }, { ref: 'To', action: 'setValue', args: ['2026-11-19 16:15'] },
      { ref: 'Apply range', action: 'press' }])
    assert.equal(await rows(page).count(), 1)
    await act([{ ref: 'Clear arrival time', action: 'press' }])
    assert.equal(await page.getByRole('button', { name: 'Clear arrival time', exact: true }).count(), 0)
    assert.match(await page.getByRole('button', { name: 'Edit arrival time' }).innerText(), /All times/)
    assert.ok(await rows(page).count() > 1)
    for (const label of ['Text', 'No scope', 'Kaunas 1', 'KUN']) {
      const option = await page.evaluate(async label => {
        const { agent } = await import('/tests/kitchen-sink-agent.mjs')
        return agent.snapshot().find(entry => !entry.offPage && entry.component === 'checkbox' && entry.label === label)
      }, label)
      assert.ok(option, `${label} option must be discoverable`)
      await act([{ ref: option.ref, action: 'setChecked', args: [true] }])
      assert.equal(await filters(page).getByRole('checkbox', { name: label, exact: true }).getAttribute('aria-checked'), 'true')
    }
    await closeFilters(page).click()
    await filters(page).waitFor({ state: 'hidden' })
    await act([{ ref: 'Reset search and filters', action: 'press' }, { ref: 'Show filters', action: 'press' }])
    for (const label of ['Text', 'No scope', 'Kaunas 1', 'KUN']) {
      assert.equal(await filters(page).getByRole('checkbox', { name: label, exact: true }).getAttribute('aria-checked'), 'false')
    }
  }, true)
})
