import { expect, test } from "vitest"
import { isProtectedTarget, looksProtectedEnvironment } from "./environmentNames"

test.each(["prod", "production", "staging", "prod-eu", "prod1", "Pre-Prod", "live", "stg2", "PRD_01", "stage", "preprod"])(
  "looksProtectedEnvironment matches %s",
  name => {
    expect(looksProtectedEnvironment(name)).toBe(true)
  },
)

test.each([null, undefined, "", "dev", "uat", "test", "unknown", "repro"])(
  "looksProtectedEnvironment rejects %s",
  name => {
    expect(looksProtectedEnvironment(name)).toBe(false)
  },
)

test("isProtectedTarget treats guarded protection as protected regardless of environment name", () => {
  expect(isProtectedTarget("customer-a", "guarded")).toBe(true)
  expect(isProtectedTarget("uat", "open")).toBe(false)
  expect(isProtectedTarget("prod-eu", "open")).toBe(true)
})
