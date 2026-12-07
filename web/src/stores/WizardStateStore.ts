import {
  getOrderedSubstepKeys,
  getVisibleSubstepKeys,
} from '@/config/wizardSteps';
import {
  pathwayTargets,
  type GateDecision,
} from '@/config/wizardOrchestrationGate';
import type {
  StepStatus,
  WizardNavState,
  WizardStep,
} from '@/types/applicationStep';
import { defineStore } from 'pinia';
import { computed, reactive, ref, shallowRef } from 'vue';
import { useRuntimeConfigStore } from './RuntimeConfigStore';

// The hashes cover normalized, log-safe snapshots (never applicant names).
function snapshotHash(snapshot: unknown): string {
  let hash = 2166136261;
  for (const character of JSON.stringify(snapshot)) {
    hash = Math.imul(hash ^ character.charCodeAt(0), 16777619);
  }
  return (hash >>> 0).toString(16).padStart(8, '0');
}

function overlayFlags(
  legacy: Record<string, boolean>,
  patch: Record<string, boolean>
) {
  const result = { ...legacy };
  for (const [key, value] of Object.entries(patch)) {
    if (value) result[key] = true;
    else delete result[key];
  }
  return result;
}

/**
 * Wizard sidebar state (visibility, status, clickability, active substep),
 * independent of any component. CHEFS schema scripts mutate it through the
 * window.wizard* bridge (see wizardBridge.ts), which is installed at app
 * bootstrap, so calls made before the sidebar mounts are never lost.
 *
 * Substep visibility has two layers:
 * - navState.hiddenSubsteps: progressive/default/resumed state, persisted.
 * - substepVisibilityOverrides: the latest explicit value a CHEFS form asked
 *   for this session. It takes precedence over navState and is never reset by
 *   init()/resume/setAllVisibility, so a form's rule result can't be wiped by
 *   a later state seed.
 */
export const useWizardStateStore = defineStore('wizardState', () => {
  const activeSubstep = ref('');
  const legacyNavState = reactive<WizardNavState>({
    hiddenSteps: {},
    hiddenSubsteps: {},
  });
  /** true = force visible, false = force hidden. */
  const substepVisibilityOverrides = reactive<Record<string, boolean>>({});
  const statusMap = reactive<Record<string, StepStatus>>({});
  const legacyDisabledMap = reactive<Record<string, boolean>>({});
  const steps = ref<WizardStep[]>([]);
  const runtime = useRuntimeConfigStore();
  const orchestrationMode = computed(() => runtime.wizardOrchestrationMode);
  const activeGateDecision = shallowRef<GateDecision | null>(null);
  const completionBlocked = computed(() =>
    orchestrationMode.value === 'active'
      ? (activeGateDecision.value?.completionBlocked ?? [])
      : []
  );
  const gateTopology = computed(() =>
    orchestrationMode.value === 'active'
      ? activeGateDecision.value?.topologyPatch
      : undefined
  );
  const applicantProjection = computed<
    GateDecision['derivedDataPatch'] | undefined
  >((previous) => {
    const next =
      orchestrationMode.value === 'active'
        ? activeGateDecision.value?.derivedDataPatch
        : undefined;
    return next?.applicantName === previous?.applicantName &&
      next?.applicantNameSelection === previous?.applicantNameSelection
      ? previous
      : next;
  });
  const applicantName = computed(
    () => applicantProjection.value?.applicantName
  );
  const navState = computed<WizardNavState>(() => {
    const patch = gateTopology.value;
    return patch
      ? {
          hiddenSteps: overlayFlags(
            legacyNavState.hiddenSteps,
            patch.hiddenSteps
          ),
          hiddenSubsteps: overlayFlags(
            legacyNavState.hiddenSubsteps,
            patch.hiddenSubsteps
          ),
        }
      : legacyNavState;
  });
  const disabledMap = computed(() => {
    const patch = gateTopology.value;
    return patch
      ? overlayFlags(legacyDisabledMap, patch.disabled)
      : legacyDisabledMap;
  });

  let cycleId = 0;
  let acceptedTopologyCycle = 0;
  let acceptedDerivedCycle = 0;
  let runs = 0;
  let topologyMismatches = 0;
  let derivedMismatches = 0;
  let staleWrites = 0;
  let suppressedWrites = 0;
  let pendingSeedMutations: Array<() => void> | null = [];
  /**
   * Bumped by every visibility mutation except init(). The primary sidebar
   * watches it to move off the active substep once that becomes hidden.
   */
  const visibilityRevision = ref(0);

  const configReady = computed(() => steps.value.length > 0);

  /** Flat ordered list of ALL substep keys derived from config. */
  const orderedSubstepKeys = computed(() => getOrderedSubstepKeys(steps.value));

  const parentByKey = computed<Record<string, string>>(() => {
    const map: Record<string, string> = {};
    for (const step of steps.value) {
      for (const sub of step.substeps) map[sub.key] = step.key;
    }
    return map;
  });

  function parentOf(substepKey: string): string | null {
    return parentByKey.value[substepKey] ?? null;
  }

  function isStepHidden(stepKey: string): boolean {
    return !!navState.value.hiddenSteps[stepKey];
  }

  function isLegacySubstepHidden(substepKey: string): boolean {
    const override = substepVisibilityOverrides[substepKey];
    if (override !== undefined) return !override;
    return !!legacyNavState.hiddenSubsteps[substepKey];
  }

  function isSubstepHidden(substepKey: string): boolean {
    return (
      gateTopology.value?.hiddenSubsteps[substepKey] ??
      isLegacySubstepHidden(substepKey)
    );
  }

  function isNavigable(substepKey: string): boolean {
    const parent = parentOf(substepKey) ?? substepKey;
    return (
      orderedSubstepKeys.value.includes(substepKey) &&
      !isStepHidden(parent) &&
      !isSubstepHidden(substepKey) &&
      !disabledMap.value[substepKey] &&
      !disabledMap.value[parent]
    );
  }

  function nearestNavigableSubstep(key: string): string | undefined {
    const ordered = orderedSubstepKeys.value;
    const index = ordered.indexOf(key);
    return (
      (index > 0 ? ordered.slice(0, index).reverse() : []).find(isNavigable) ??
      ordered.find(isNavigable)
    );
  }

  function nextGateCycle(): number {
    return ++cycleId;
  }

  function auditGateWrite(domain: 'topology' | 'derivedData', keys: string[]) {
    if (keys.length === 0) return;
    suppressedWrites++;
    console.debug('[wizard.finalGate.write-suppressed]', {
      domain,
      keys,
      cycleId,
      activeSource: 'gate',
      suppressedWrites,
    });
  }

  function applyGateDecision(
    decision: GateDecision,
    legacyApplicantName: unknown
  ) {
    if (
      decision.mode !== orchestrationMode.value ||
      decision.cycleId <= acceptedTopologyCycle ||
      decision.cycleId <= acceptedDerivedCycle
    ) {
      console.debug('[wizard.finalGate.stale-write]', {
        cycleId: decision.cycleId,
        staleWrites: ++staleWrites,
      });
      return;
    }
    acceptedTopologyCycle = decision.cycleId;
    acceptedDerivedCycle = decision.cycleId;

    const topology = decision.topologyPatch;
    const topologyDiff: {
      family: string;
      key: string;
      legacy: boolean;
      gate: boolean;
      severity: 'critical' | 'warning';
    }[] = [];
    const legacySnapshot: unknown[] = [];
    const gateSnapshot: unknown[] = [];
    for (const [family, values, read] of [
      [
        'hiddenSteps',
        topology.hiddenSteps,
        (key: string) => !!legacyNavState.hiddenSteps[key],
      ],
      ['hiddenSubsteps', topology.hiddenSubsteps, isLegacySubstepHidden],
      [
        'disabled',
        topology.disabled,
        (key: string) => !!legacyDisabledMap[key],
      ],
    ] as const) {
      for (const key of Object.keys(values).sort()) {
        const legacy = read(key);
        const gate = values[key];
        legacySnapshot.push([family, key, legacy]);
        gateSnapshot.push([family, key, gate]);
        if (legacy !== gate) {
          const parent = parentOf(key);
          const hiddenParent =
            parent &&
            topology.hiddenSteps[parent] &&
            legacyNavState.hiddenSteps[parent];
          topologyDiff.push({
            family,
            key,
            legacy,
            gate,
            severity: hiddenParent ? 'warning' : 'critical',
          });
        }
      }
    }
    const legacyName = String(legacyApplicantName ?? '').trim();
    const gateName = decision.derivedDataPatch.applicantName;
    const derivedDiff =
      gateName !== undefined && gateName !== legacyName
        ? [
            {
              key: 'applicantName',
              legacyPresent: !!legacyName,
              gatePresent: !!gateName,
              severity: 'critical',
            },
          ]
        : [];
    const completionDiff = decision.completionBlocked.filter(
      (key) => statusMap[key] === 'completed'
    );
    runs++;
    if (topologyDiff.length) topologyMismatches++;
    if (derivedDiff.length) derivedMismatches++;
    console.debug('[wizard.finalGate.decision]', {
      cycleId: decision.cycleId,
      trigger: decision.trigger,
      mode: decision.mode,
      activeSource: decision.mode === 'active' ? 'gate' : 'legacy',
      hashes: {
        topology: {
          legacy: snapshotHash(legacySnapshot),
          gate: snapshotHash(gateSnapshot),
        },
        derivedData: {
          legacy: snapshotHash([!!legacyName, 'baseline']),
          gate: snapshotHash([
            !!gateName,
            derivedDiff.length ? 'changed' : 'baseline',
          ]),
        },
      },
      topologyDiff,
      derivedDiff,
      completionDiff,
      bansAfter: topology.bansAfter,
      metrics: {
        runs,
        topologyMismatches,
        derivedMismatches,
        topologyMismatchRate: topologyMismatches / runs,
        derivedMismatchRate: derivedMismatches / runs,
        staleWrites,
        suppressedWrites,
        latencyMs: decision.latencyMs,
      },
    });

    if (decision.mode !== 'active') return;
    const previous = activeGateDecision.value?.topologyPatch;
    const changed = JSON.stringify(previous) !== JSON.stringify(topology);
    // Both domains read the same snapshot. No partially applied decision is
    // observable, and identical topology retains its reference.
    activeGateDecision.value =
      changed || !previous
        ? decision
        : { ...decision, topologyPatch: previous };
    invalidateBlockedCompletions();
    if (changed) visibilityRevision.value++;
  }

  /** Visible substeps in config order. */
  const visibleSubstepsOrdered = computed<string[]>(() =>
    getVisibleSubstepKeys(
      orderedSubstepKeys.value,
      parentOf,
      isStepHidden,
      isSubstepHidden
    )
  );

  function replaceRecord<T>(
    target: Record<string, T>,
    next?: Record<string, T>
  ) {
    Object.keys(target).forEach((k) => delete target[k]);
    Object.assign(target, next ?? {});
  }

  function mutate(update: () => void) {
    pendingSeedMutations?.push(update);
    update();
  }

  function isCompletionBlocked(substepKey: string): boolean {
    return completionBlocked.value.includes(substepKey);
  }

  // Reset completion, rather than hiding it: a replacement answer still
  // needs to pass the form's validation before the substep is completed again.
  function invalidateBlockedCompletions() {
    for (const key of completionBlocked.value) {
      if (statusMap[key] === 'completed') statusMap[key] = 'incomplete';
    }
  }

  /** Seeds state (initial load / resume). Leaves visibility overrides intact. */
  function init(
    initialStep: string,
    initialNavState: WizardNavState,
    initialStatusMap: Record<string, StepStatus>,
    initialDisabledMap: Record<string, boolean>
  ) {
    const pending = pendingSeedMutations;
    pendingSeedMutations = null;
    activeSubstep.value = initialStep;
    replaceRecord(legacyNavState.hiddenSteps, initialNavState.hiddenSteps);
    replaceRecord(
      legacyNavState.hiddenSubsteps,
      initialNavState.hiddenSubsteps
    );
    replaceRecord(statusMap, initialStatusMap);
    replaceRecord(legacyDisabledMap, initialDisabledMap);
    pending?.forEach((update) => update());
    invalidateBlockedCompletions();
  }

  // ── Step config + deferred calls ──────────────────────────────────────────
  // banPathwayAfter needs the step order; calls made before the config loads
  // are held and replayed in order once setSteps() runs.
  const pendingUntilConfig: Array<() => void> = [];
  const MAX_PENDING = 50;

  function whenConfigReady(fn: () => void) {
    if (configReady.value) {
      fn();
      return;
    }
    if (pendingUntilConfig.length >= MAX_PENDING) {
      const dropped = pendingUntilConfig.shift();
      pendingSeedMutations =
        pendingSeedMutations?.filter((update) => update !== dropped) ?? null;
      console.warn(
        '[WizardStateStore] Dropped oldest queued call; step config not loaded.'
      );
    }
    pendingUntilConfig.push(fn);
  }

  function setSteps(nextSteps: WizardStep[]) {
    steps.value = nextSteps;
    if (!configReady.value) return;
    const queued = pendingUntilConfig.splice(0);
    queued.forEach((fn) => fn());
  }

  // ── Mutations ─────────────────────────────────────────────────────────────

  function setStepStatus(substepKey: string, status: StepStatus | null) {
    mutate(() => {
      if (status) {
        statusMap[substepKey] =
          status === 'completed' && isCompletionBlocked(substepKey)
            ? 'incomplete'
            : status;
      } else delete statusMap[substepKey];
    });
  }

  function setAllStatuses(map: Record<string, StepStatus>) {
    const snapshot = { ...map };
    mutate(() => {
      replaceRecord(statusMap, snapshot);
      invalidateBlockedCompletions();
    });
  }

  function setStepVisibility(stepKey: string, isVisible: boolean) {
    if (gateTopology.value?.hiddenSteps[stepKey] === isVisible)
      auditGateWrite('topology', [stepKey]);
    mutate(() => {
      if (isVisible) delete legacyNavState.hiddenSteps[stepKey];
      else legacyNavState.hiddenSteps[stepKey] = true;
    });
    visibilityRevision.value++;
  }

  /** Writes the persisted layer only (dev controls / legacy direct use). */
  function setSubstepVisibility(substepKey: string, isVisible: boolean) {
    if (gateTopology.value?.hiddenSubsteps[substepKey] === isVisible)
      auditGateWrite('topology', [substepKey]);
    mutate(() => {
      if (isVisible) delete legacyNavState.hiddenSubsteps[substepKey];
      else legacyNavState.hiddenSubsteps[substepKey] = true;
    });
    visibilityRevision.value++;
  }

  /**
   * Visibility requested by a CHEFS form. Recorded as an override (wins over
   * navState, survives init/resume) and written through to navState so it is
   * persisted with the rest of the host wizard state as before.
   */
  function setSubstepVisibilityOverride(
    substepKey: string,
    isVisible: boolean
  ) {
    const persistedHidden = !!legacyNavState.hiddenSubsteps[substepKey];
    if (
      substepVisibilityOverrides[substepKey] === isVisible &&
      persistedHidden === !isVisible
    ) {
      return;
    }
    if (gateTopology.value?.hiddenSubsteps[substepKey] === isVisible)
      auditGateWrite('topology', [substepKey]);
    mutate(() => {
      substepVisibilityOverrides[substepKey] = isVisible;
      if (isVisible) delete legacyNavState.hiddenSubsteps[substepKey];
      else legacyNavState.hiddenSubsteps[substepKey] = true;
    });
    visibilityRevision.value++;
  }

  function clearSubstepVisibilityOverrides() {
    mutate(() => replaceRecord(substepVisibilityOverrides, {}));
    visibilityRevision.value++;
  }

  function setAllVisibility(nextState: WizardNavState) {
    const hiddenSteps = { ...nextState.hiddenSteps };
    const hiddenSubsteps = { ...nextState.hiddenSubsteps };
    const patch = gateTopology.value;
    if (patch) {
      auditGateWrite('topology', [
        ...new Set([
          ...Object.keys(patch.hiddenSteps).filter(
            (key) => !!hiddenSteps[key] !== patch.hiddenSteps[key]
          ),
          ...Object.keys(patch.hiddenSubsteps).filter(
            (key) => !!hiddenSubsteps[key] !== patch.hiddenSubsteps[key]
          ),
        ]),
      ]);
    }
    mutate(() => {
      replaceRecord(legacyNavState.hiddenSteps, hiddenSteps);
      replaceRecord(legacyNavState.hiddenSubsteps, hiddenSubsteps);
    });
    visibilityRevision.value++;
  }

  function setStepClickable(stepKey: string, isClickable: boolean) {
    if (gateTopology.value?.disabled[stepKey] === isClickable)
      auditGateWrite('topology', [stepKey]);
    mutate(() => {
      if (isClickable) delete legacyDisabledMap[stepKey];
      else legacyDisabledMap[stepKey] = true;
    });
  }

  /**
   * Disables (isBanned true) or re-enables (false) every step/substep that
   * comes after stepKey in config order. A substep key bans everything after
   * that exact substep (including its own later siblings); a top-level step
   * key bans everything after that step's final substep. Can re-lock substeps
   * already unlocked, so a substep's own watcher can retroactively ban the
   * pathway once it discovers it's invalid and un-ban it once fixed.
   */
  function banPathwayAfter(stepKey: string, isBanned: boolean) {
    const update = () => {
      const targets = pathwayTargets(steps.value, stepKey);
      auditGateWrite(
        'topology',
        targets.filter((key) => {
          const owned = gateTopology.value?.disabled[key];
          return owned !== undefined && owned !== isBanned;
        })
      );
      for (const key of targets) {
        if (isBanned) legacyDisabledMap[key] = true;
        else delete legacyDisabledMap[key];
      }
    };
    pendingSeedMutations?.push(update);
    whenConfigReady(update);
  }

  /**
   * Rejects bridge calls from a CHEFS form that isn't the active step (e.g. a
   * still-mounted earlier step recalculating). Before the step config has
   * loaded there's nothing to compare against, so calls are accepted.
   */
  function isActiveBridgeSource(sourceStepKey?: string): boolean {
    if (!sourceStepKey || !configReady.value || pendingSeedMutations !== null)
      return true;
    const activeRoot = parentOf(activeSubstep.value) ?? activeSubstep.value;
    const sourceRoot = parentOf(sourceStepKey) ?? sourceStepKey;
    if (sourceRoot === activeRoot) return true;
    console.warn(
      `[WizardStateStore] Ignored bridge call from inactive step "${sourceRoot}".`
    );
    return false;
  }

  /** Full reset (new session / tests). */
  function reset() {
    activeGateDecision.value = null;
    acceptedTopologyCycle = acceptedDerivedCycle = cycleId;
    pendingSeedMutations = null;
    init('', { hiddenSteps: {}, hiddenSubsteps: {} }, {}, {});
    pendingSeedMutations = [];
    replaceRecord(substepVisibilityOverrides, {});
    pendingUntilConfig.splice(0);
    steps.value = [];
    visibilityRevision.value = 0;
    runs =
      topologyMismatches =
      derivedMismatches =
      staleWrites =
      suppressedWrites =
        0;
  }

  return {
    activeSubstep,
    navState,
    substepVisibilityOverrides,
    statusMap,
    disabledMap,
    applicantName,
    applicantProjection,
    orchestrationMode,
    steps,
    visibilityRevision,
    configReady,
    orderedSubstepKeys,
    visibleSubstepsOrdered,
    parentOf,
    isStepHidden,
    isSubstepHidden,
    isNavigable,
    isCompletionBlocked,
    nearestNavigableSubstep,
    nextGateCycle,
    applyGateDecision,
    auditGateWrite,
    init,
    setSteps,
    setStepStatus,
    setAllStatuses,
    setStepVisibility,
    setSubstepVisibility,
    setSubstepVisibilityOverride,
    clearSubstepVisibilityOverrides,
    setAllVisibility,
    setStepClickable,
    banPathwayAfter,
    isActiveBridgeSource,
    reset,
  };
});
