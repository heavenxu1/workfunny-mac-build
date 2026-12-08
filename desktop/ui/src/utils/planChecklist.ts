import type { PlanStep } from '@/bridge/types'

/**
 * Returns true when a plan checklist has at least one step and every step
 * has reached a terminal completed state (`done` or `skipped`).
 */
export function isPlanChecklistCompleted(steps: readonly PlanStep[] | null | undefined): boolean {
  if (!Array.isArray(steps) || steps.length === 0) return false
  return steps.every((s) => s.status === 'done' || s.status === 'skipped')
}

export interface PlanChecklistTransitionInput {
  currentExpanded: boolean
  sessionChanged: boolean
  steps: readonly PlanStep[]
  prevStepsCount: number
  prevCompleted: boolean
  isStreaming: boolean
  prevStreaming: boolean
}

/**
 * Computes the next expanded/collapsed state for the live task checklist (Option A):
 * - Switching sessions: collapsed if already completed (e.g. 3/3), expanded if active/incomplete.
 * - New or resumed incomplete steps: automatically expands so progress is visible.
 * - Completing all steps once the turn finishes (or receiving all-done while idle): automatically collapses to a single-line summary bar.
 * - Otherwise preserves the user's manual toggle state.
 */
export function resolvePlanChecklistExpanded(input: PlanChecklistTransitionInput): boolean {
  const hasSteps = input.steps.length > 0
  if (!hasSteps) {
    return false
  }

  const completed = isPlanChecklistCompleted(input.steps)

  if (input.sessionChanged) {
    return !completed
  }

  // A brand-new plan appeared or a previously completed plan received unfinished steps -> expand
  if (!completed && (input.prevStepsCount === 0 || input.prevCompleted)) {
    return true
  }

  // Auto-collapse once all steps are done/skipped and the turn is no longer actively streaming
  if (completed && !input.isStreaming && (!input.prevCompleted || input.prevStreaming)) {
    return false
  }

  return input.currentExpanded
}
