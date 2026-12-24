import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, receptionId] = process.argv.slice(2);
assert.match(receptionId, /^[0-9a-f-]{36}$/);
await checkLiveWeb(gateway, async (page, origin) => {
    await page.goto(`${origin}/packets?packetMode=receptions&reception=${receptionId}`);
    const path = page.getByRole("region", { name: "Path", exact: true });
    await path
        .getByText(/policy|excluded/i)
        .first()
        .waitFor();
    assert.match(await path.innerText(), /00/);
});
