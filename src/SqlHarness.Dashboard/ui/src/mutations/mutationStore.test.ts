import { expect, test } from "vitest"
import { mutationStore, type PendingMutation } from "./mutationStore"

const pending = (requestId: string): PendingMutation => ({
  requestId,
  request: { profile: "db", server: "server", database: "database", engine: "postgres", tier: "dml", digest: "same-digest", grantees: [], sql: "update x", parameters: [] },
  environment: "dev", writerSameAsReader: false, expiresAt: new Date(Date.now() + 60_000).toISOString(),
})

test("a digest join keeps the original visible approval request", () => {
  mutationStore.reset()
  const original = pending("r-1")
  mutationStore.synchronize([original])
  mutationStore.add(pending("r-2"))
  expect(mutationStore.getSnapshot().pending).toEqual([original])
  mutationStore.remove("r-1", "denied")
  mutationStore.add(pending("r-2"))
  expect(mutationStore.getSnapshot().pending.map(item => item.requestId)).toEqual(["r-2"])
  mutationStore.reset()
})

test("removing an unknown request does not publish a terminal toast", () => {
  mutationStore.reset()
  mutationStore.remove("never-shown", "cancelled")
  expect(mutationStore.getSnapshot().terminal).toBeNull()
  mutationStore.reset()
})
