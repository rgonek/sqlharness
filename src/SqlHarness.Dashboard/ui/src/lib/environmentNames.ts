const PROTECTED_WORDS = new Set(["prod", "prd", "production", "live", "staging", "stage", "stg", "preprod"])

/** Mirrors SqlHarness.Core.Targets.EnvironmentNames.LooksProtected: non-letters end a word. */
export function looksProtectedEnvironment(name: string | null | undefined): boolean {
  if (!name) return false
  const words = name.match(/[A-Za-z]+/g)
  return words !== null && words.some(word => PROTECTED_WORDS.has(word.toLowerCase()))
}

export function isProtectedTarget(environment: string | null | undefined, protection?: string | null): boolean {
  return protection?.toLowerCase() === "guarded" || looksProtectedEnvironment(environment)
}
