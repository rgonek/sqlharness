import { afterEach, beforeEach } from "vitest"
import { assertNoUnexpectedRequests, cancelTestQueries, installNetworkIsolation, restoreNetworkIsolation } from "@/test/network"

const dom = typeof window === "undefined" ? undefined : await import("./setup-dom")

beforeEach(() => {
  dom?.resetDomStorage()
  installNetworkIsolation()
})

afterEach(async () => {
  try {
    dom?.cleanup()
    await cancelTestQueries()
    assertNoUnexpectedRequests()
  } finally {
    restoreNetworkIsolation()
  }
})
