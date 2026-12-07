<template>
  <div class="step-form-viewer" ref="viewerEl">
    <!--
      One slot per step. Each is created once on first activation and kept
      alive with v-show — navigating away does NOT destroy the instance.
    -->
    <template v-for="stepKey in props.stepKeys" :key="stepKey">
      <div v-if="initializedSteps.has(stepKey)" v-show="activeStep === stepKey">
        <!-- Per-step loading -->
        <div v-if="stepStates[stepKey] === 'loading'" class="step-form-loading">
          <div class="spinner-border text-primary" role="status">
            <span class="sr-only">Loading, please wait…</span>
          </div>
          <p class="mt-2 text-muted">Loading form…</p>
        </div>

        <!-- Per-step error -->
        <div
          v-else-if="stepStates[stepKey] === 'error'"
          class="alert alert-danger"
          role="alert"
        >
          <strong>Failed to load the form.</strong>
          {{ stepErrors[stepKey] }}
          <div class="mt-2">
            <button
              class="btn btn-sm btn-outline-danger"
              @click="initStep(stepKey)"
            >
              Retry
            </button>
          </div>
        </div>

        <div
          v-if="stepKey === 'form-applicant' && courtLocationLoading[stepKey]"
          class="text-muted mb-2"
          role="status"
          aria-live="polite"
        >
          Loading courthouse locations…
        </div>

        <div
          v-if="stepKey === 'form-applicant' && courtLocationErrors[stepKey]"
          class="alert alert-warning"
          role="alert"
          aria-live="polite"
        >
          <strong>Courthouse locations could not be loaded.</strong>
          {{ courtLocationErrors[stepKey] }}
          <button
            class="btn btn-sm btn-outline-primary ms-2"
            type="button"
            :disabled="courtLocationLoading[stepKey]"
            @click="loadCourtLocations(stepKey, stepEls[stepKey], true)"
          >
            Retry
          </button>
        </div>

        <!-- CHEFS form mount point — persists in DOM once created -->
        <div
          v-show="stepStates[stepKey] === 'ready'"
          :ref="(el) => setContainer(stepKey, el as HTMLElement | null)"
          class="chefs-form-viewer"
        ></div>
      </div>
    </template>
  </div>
</template>

<script setup lang="ts">
  import {
    getPreferredWizardStateCarrierKey,
    resolveLatestResumeState,
    sanitizeStepDataForSave,
    type ResumeWizardState,
  } from '@/components/wizard/resumeWizardState';
  import { useWizardState } from '@/composables/useWizardState';
  import ChefsService from '@/services/ChefsService';
  import CourtLocationService from '@/services/CourtLocationService';
  import ReportService from '@/services/ReportService';
  import {
    applyCourtLocationOptions,
    getSupremeCourtOptions,
  } from '@/utils/courtLocations';
  import { pinia } from '@/stores/pinia';
  import { recalculateForm } from '@/utils/formioRecalculate';
  import {
    buildNotifyPeopleRows,
    isNotifyRowComplete,
    summarizeNotifyRecipients,
  } from '@/utils/notifyRecipients';
  import { mergeIntoFormData } from '@/utils/formioMergeData';
  import { useWizardDataStore } from '@/stores/WizardDataStore';
  import {
    APPLICANT_STEP,
    applyApplicantProjection,
  } from '@/config/wizardOrchestrationGate';
  import { useWizardStateStore } from '@/stores/WizardStateStore';
  import chefsFormStylesUrl from '@/styles/chefs-form.scss?url';
  import {
    createPdfPreviewBridge,
    type PdfPreviewBridge,
  } from '@/utils/pdfPreviewBridge';
  import {
    inject,
    nextTick,
    onMounted,
    onUnmounted,
    reactive,
    ref,
    watch,
  } from 'vue';

  const { activeSubstep: wizardActiveSubstep, statusMap } = useWizardState();
  const wizardDataStore = useWizardDataStore();
  const wizardStateStore = useWizardStateStore(pinia);

  // ── Template ref ──────────────────────────────────────────────────────
  const viewerEl = ref<HTMLElement | null>(null);

  function scrollToTop() {
    nextTick(() => {
      viewerEl.value?.scrollIntoView({ behavior: 'auto', block: 'start' });
    });
  }

  // ── Props ─────────────────────────────────────────────────────────────────
  interface Props {
    /** The active step key, e.g. "step1", "step3". Controls which form is shown. */
    activeStep: string;
    /** Read-only mode – disables auto-save and submit. */
    readOnly?: boolean;
    /** Auto-save debounce in ms. 0 disables auto-save. Default: 3000. */
    autoSaveThrottle?: number;
    /**
     * Logical step keys that map to CHEFS forms on the backend, in display order.
     * Supplied from the backend sidebar structure (GET /api/Chefs/Sidebar).
     */
    stepKeys: string[];
    /** Raw submission_data JSON loaded from DB when resuming. */
    initialSubmissionData?: string | null;
    /** Logical key for the survey/pre-qualifying form step. */
    surveyStepKey?: string;
    /** Lookup from substep key to parent step key (and step->step identity). */
    substepToStepMap?: Record<string, string>;
    /** Public ID of the parent submission — required for step-based auto-save. */
    submissionPublicId?: string | null;
  }

  const props = withDefaults(defineProps<Props>(), {
    autoSaveThrottle: 3000,
    initialSubmissionData: null,
    surveyStepKey: '',
    substepToStepMap: () => ({}),
    submissionPublicId: null,
  });

  function getSurveyStepKey(): string {
    return props.surveyStepKey || props.stepKeys[0] || '';
  }

  function waitForStepConfiguration(): Promise<void> {
    if (props.stepKeys.length > 0) return Promise.resolve();

    return new Promise((resolve) => {
      const stop = watch(
        () => props.stepKeys.length,
        (length) => {
          if (length > 0) {
            stop();
            resolve();
          }
        }
      );
    });
  }

  function resolveParentStepKey(key: string): string | null {
    if (!key) return null;
    if (props.stepKeys.includes(key)) return key;
    return props.substepToStepMap[key] ?? null;
  }

  function isSurveyStep(stepKey: string): boolean {
    return stepKey === getSurveyStepKey();
  }

  /**
   * The currently active step carries the host app's activeStep/activeSubstep/
   * navState/statusMap/disabledMap as an extra plain data key (hostWizardState)
   * on its own CHEFS form data - no schema component needed, and it persists
   * via the same per-step save/load API as the step's real fields, so it
   * follows the submission across devices.
   *
   * Uses whichever step actually has a live element: the active step is
   * always live (it's what's rendered), unlike a fixed step - the survey is
   * excluded from background preload, so on a resumed session that lands
   * directly on a later step, the survey is never initialized and would
   * silently never receive writes.
   */
  const latestHostWizardState = ref<ResumeWizardState | null>(null);

  function getStateCarrierStepKey(): string {
    return getPreferredWizardStateCarrierKey(
      props.stepKeys,
      getSurveyStepKey(),
      props.activeStep,
      stepEls
    );
  }

  /** Writes the current activeStep/activeSubstep/navState/statusMap/disabledMap
   * onto the survey step's own data and schedules a normal save for it. */
  function persistHostWizardState() {
    if (props.readOnly) return;
    const surveyKey = getSurveyStepKey();
    const snapshot: ResumeWizardState = {
      activeStep: props.activeStep,
      activeSubstep: wizardActiveSubstep.value,
      hiddenSteps: { ...wizardStateStore.navState.hiddenSteps },
      hiddenSubsteps: { ...wizardStateStore.navState.hiddenSubsteps },
      statusMap: { ...statusMap },
      disabledMap: { ...wizardStateStore.disabledMap },
    };

    latestHostWizardState.value = snapshot;

    if (!surveyKey) return;
    const carrierKey = getStateCarrierStepKey();
    if (carrierKey !== surveyKey) return;

    visitedSteps.add(surveyKey);

    const surveyData = {
      ...wizardDataStore.getStepData(surveyKey),
      hostWizardState: JSON.stringify(snapshot),
    };
    wizardDataStore.setStepData(surveyKey, surveyData);

    markStepDirty(surveyKey);

    const el = stepEls[surveyKey];
    if (el?.formioInstance?.data) {
      el.formioInstance.data.hostWizardState = JSON.stringify(snapshot);
      if (wizardStateStore.orchestrationMode !== 'active')
        captureStepData(surveyKey);
    }
  }

  // ── Emits ─────────────────────────────────────────────────────────────────
  const emit = defineEmits<{
    (e: 'submitted', stepKey: string, submissionId: string): void;
    (e: 'form-error', error: unknown): void;
    (e: 'saved', stepKey: string, submissionId: string): void;
    /** Fired once the step0 pre-qualifying survey sets data.showStepFunction = true. */
    (e: 'survey-complete'): void;
    /** Fired on first auto-save when no submission exists yet. Parent must create the submission. */
    (e: 'needs-submission', stepKey: string): void;
    /** Fired after hydration when a saved host wizard state is found on the carrier step. */
    (
      e: 'resume-wizard-state',
      state: {
        activeStep: string;
        activeSubstep: string;
        hiddenSteps: Record<string, boolean>;
        hiddenSubsteps: Record<string, boolean>;
        statusMap: Record<string, string>;
        disabledMap: Record<string, boolean>;
      }
    ): void;
    (e: 'hydration-complete'): void;
    /** Fired once a step's form finishes loading (or times out) and is shown. */
    (e: 'step-ready', stepKey: string): void;
  }>();

  // ── Services ──────────────────────────────────────────────────────────────
  const chefsService = inject<ChefsService>('chefsService')!;
  const courtLocationService = inject<CourtLocationService>(
    'courtLocationService'
  );
  const reportService = inject<ReportService>('reportService')!;

  // Track generated blob URLs so they can be revoked on component teardown.
  const activeBlobUrls = new Set<string>();
  let pdfBridge: PdfPreviewBridge | null = null;

  // ── Per-step state ────────────────────────────────────────────────────────
  type ViewState = 'loading' | 'ready' | 'error';

  /** Steps whose container div has been added to the DOM and init started. */
  const initializedSteps = reactive(new Set<string>());

  /** Steps the user actually navigated to — as opposed to silently background-preloaded. Only these autosave. */
  const visitedSteps = new Set<string>();

  /** Loading/ready/error state per step. */
  const stepStates = reactive<Record<string, ViewState>>({});

  /** Error message per step. */
  const stepErrors = reactive<Record<string, string>>({});

  const courtLocationErrors = reactive<Record<string, string>>({});
  const courtLocationLoading = reactive<Record<string, boolean>>({});
  const courtLocationRequests = new WeakMap<object, Promise<void>>();
  const courtLocationLoaded = new WeakSet<object>();

  /** DOM container refs — populated by the :ref callback once the div mounts. */
  const containers: Record<string, HTMLElement | null> = {};

  /** CHEFS web-component element per step. */
  const stepEls: Record<string, any> = {};

  async function loadCourtLocations(
    stepKey: string,
    el: any,
    retry = false
  ): Promise<void> {
    const form = el?.formioInstance;
    if (
      stepKey !== 'form-applicant' ||
      !form ||
      unmounted ||
      stepEls[stepKey] !== el
    ) {
      return;
    }
    if (courtLocationRequests.has(form)) {
      return courtLocationRequests.get(form);
    }
    if (courtLocationLoaded.has(form) && !retry) return;

    courtLocationErrors[stepKey] = '';
    courtLocationLoading[stepKey] = true;

    const request = (async () => {
      try {
        if (!courtLocationService) {
          throw new Error('The court location service is unavailable.');
        }

        const result = await courtLocationService.getCourtLocations();
        const options = getSupremeCourtOptions(result?.courts ?? []);
        if (options.length === 0) {
          throw new Error('No Supreme Court locations were returned.');
        }

        if (unmounted || stepEls[stepKey] !== el) return;
        applyCourtLocationOptions(form, options);
        courtLocationLoaded.add(form);
      } catch (error) {
        if (unmounted || stepEls[stepKey] !== el) return;
        console.error('Failed to load courthouse locations:', error);
        courtLocationErrors[stepKey] =
          'Please check your connection and try again.';
      } finally {
        if (!unmounted && stepEls[stepKey] === el) {
          courtLocationLoading[stepKey] = false;
        }
      }
    })();

    courtLocationRequests.set(form, request);
    try {
      await request;
    } finally {
      if (courtLocationRequests.get(form) === request) {
        courtLocationRequests.delete(form);
      }
    }
  }

  /**
   * Snapshot of each step's own field keys, captured in formio:ready BEFORE
   * we inject accumulated data from other steps. Used to filter what we store
   * back into WizardDataStore — so each step saves only its own fields, not
   * the cross-step data we injected for CHEFS form logic to read.
   */
  const stepOwnedKeys: Record<string, Set<string>> = {};

  /**
   * Keys injected from accumulated cross-step data at formio:ready time.
   * Used to distinguish true step-owned dynamic keys from injected keys.
   */
  const stepInjectedKeys: Record<string, Set<string>> = {};

  interface StepCaptureShape {
    containerKeys: Set<string>;
    containerFieldKeys: Record<string, Set<string>>;
  }
  const stepCaptureShapes: Record<string, StepCaptureShape> = {};

  /** Keys owned by wizard runtime. */
  const CAPTURE_EXCLUDED_KEYS = new Set<string>([
    'currentStep',
    'currentSubstep',
    'wizardStatusState',
    'wizardNavState',
    'wizardDisabledSteps',
    'showStepFunction',
    'showSurvey2',
    'animationDebounceScript',
  ]);

  /** True once hydrateFromPersistedPayload() has finished. */
  const hydrationDone = ref(false);

  /**
   * Suppressed until all initially-loaded forms have settled after hydration.
   * Prevents preloaded forms from auto-saving empty/default data that would
   * overwrite real persisted data on resume.
   */
  const autoSaveEnabled = ref(false);

  /** Set on unmount — prevents stale callbacks (timers, deferred formio events)
   *  from writing to the shared Pinia store after the component is destroyed. */
  let unmounted = false;

  /** Handle for the autoSaveEnabled setTimeout so it can be cancelled on unmount. */
  let autoSaveEnableTimer: ReturnType<typeof setTimeout> | null = null;

  /** Per-step async plumbing (timers, save locks). */
  interface StepRuntime {
    readyTimer: ReturnType<typeof setTimeout> | null;
    debounceTimer: ReturnType<typeof setTimeout> | null;
    saveChain: Promise<void>;
    formReady: boolean;
    /** True once the user has made a real change (after autoSaveEnabled). */
    dirty: boolean;
    changeVersion: number;
    savedVersion: number;
    submissionId: string | undefined;
  }
  const stepRuntime: Record<string, StepRuntime> = {};

  interface PersistedWizardPayload {
    version: number;
    wizard: {
      activeSubstep: string;
      navState: {
        hiddenSteps: Record<string, boolean>;
        hiddenSubsteps: Record<string, boolean>;
      };
      statusMap: Record<string, string>;
      disabledMap: Record<string, boolean>;
      stepSubmissionIds: Record<string, string>;
    };
    steps: Record<string, Record<string, any>>;
  }

  function buildPersistedPayload(): PersistedWizardPayload {
    const stepSubmissionIds: Record<string, string> = {};
    for (const key of Object.keys(stepRuntime)) {
      const id = stepRuntime[key]?.submissionId;
      if (id) stepSubmissionIds[key] = id;
    }

    return {
      version: 1,
      wizard: {
        activeSubstep: wizardActiveSubstep.value,
        navState: {
          hiddenSteps: { ...wizardStateStore.navState.hiddenSteps },
          hiddenSubsteps: { ...wizardStateStore.navState.hiddenSubsteps },
        },
        statusMap: { ...statusMap },
        disabledMap: { ...wizardStateStore.disabledMap },
        stepSubmissionIds,
      },
      steps: wizardDataStore.getPersistedSteps(),
    };
  }

  async function hydrateFromPersistedPayload() {
    // Clear any leftover data from a previous application session, including
    // visibility the previous application's CHEFS forms asked for.
    wizardDataStore.reset();
    wizardStateStore.clearSubstepVisibilityOverrides();
    // If we have a submission ID, try loading step data from the API first.
    if (props.submissionPublicId) {
      try {
        await waitForStepConfiguration();
        if (unmounted) return;
        const allSteps = await chefsService.getAllStepData(
          props.submissionPublicId
        );
        if (unmounted) return;

        for (const step of allSteps) {
          if (step.formId === '__wizard_state__') continue;
          if (step.data) {
            try {
              const parsed = JSON.parse(step.data);
              if (parsed && typeof parsed === 'object') {
                const cleaned = sanitizeStepDataForSave(
                  step.formId,
                  getSurveyStepKey(),
                  parsed
                );
                wizardDataStore.setStepData(step.formId, cleaned);
              }
            } catch {
              // Ignore malformed per-step payloads.
            }
          }
        }

        const savedResumeState = resolveLatestResumeState(
          allSteps,
          getSurveyStepKey()
        );
        if (savedResumeState) {
          emit('resume-wizard-state', savedResumeState);
        }
        return; // Hydrated from API — skip legacy payload parsing.
      } catch {
        // Failed to hydrate from API — fall through to legacy payload parsing.
      }
    }

    // Legacy fallback: hydrate from initialSubmissionData JSON blob.
    if (unmounted || !props.initialSubmissionData) return;
    try {
      const parsed = JSON.parse(
        props.initialSubmissionData
      ) as Partial<PersistedWizardPayload>;
      const savedSteps = parsed?.steps;
      if (savedSteps && typeof savedSteps === 'object') {
        for (const [stepKey, data] of Object.entries(savedSteps)) {
          if (data && typeof data === 'object') {
            wizardDataStore.setStepData(stepKey, data);
          }
        }
      }

      const savedIds = parsed?.wizard?.stepSubmissionIds;
      if (savedIds && typeof savedIds === 'object') {
        for (const [stepKey, submissionId] of Object.entries(savedIds)) {
          if (!submissionId) continue;
          const rt = getRuntime(stepKey);
          rt.submissionId = submissionId;
        }
      }
    } catch {
      // Ignore malformed payloads and continue as a new in-memory session.
    }
  }

  interface PendingFocusRequest {
    substepKey: string;
    fieldKey: string;
  }

  const pendingFocus = ref<PendingFocusRequest | null>(null);
  let suppressAutoScrollUntil = 0;

  function shouldAutoScrollToTop(): boolean {
    if (pendingFocus.value) return false;
    return Date.now() > suppressAutoScrollUntil;
  }

  function getRuntime(stepKey: string): StepRuntime {
    if (!stepRuntime[stepKey]) {
      stepRuntime[stepKey] = {
        readyTimer: null,
        debounceTimer: null,
        saveChain: Promise.resolve(),
        formReady: false,
        dirty: false,
        changeVersion: 0,
        savedVersion: 0,
        submissionId: undefined,
      };
    }
    return stepRuntime[stepKey];
  }

  function tryFocusField(substepKey: string, fieldKey: string): boolean {
    const parentStep = resolveParentStepKey(substepKey);
    if (!parentStep || parentStep !== props.activeStep) return false;

    const el = stepEls[parentStep];
    const formio = el?.formioInstance;
    if (!formio) return false;
    const searchRoot =
      (formio?.element as ParentNode | null) ||
      ((el as any)?.shadowRoot as ParentNode | null) ||
      (el as HTMLElement);

    const comp = formio.getComponent?.(fieldKey);

    if (comp) {
      const compEl = comp.element instanceof HTMLElement ? comp.element : null;
      if (compEl) {
        compEl.scrollIntoView({ behavior: 'smooth', block: 'center' });
      }
      if (typeof comp.focus === 'function') {
        try {
          comp.focus();
          return true;
        } catch {
          // Continue to DOM fallback below.
        }
      }
    }

    if (!searchRoot || typeof searchRoot.querySelector !== 'function')
      return false;

    const directMatch = searchRoot.querySelector(
      `.formio-component-${fieldKey}`
    );
    const namedMatch = searchRoot.querySelector(`[name="${fieldKey}"]`);
    const wrapper =
      (directMatch instanceof HTMLElement ? directMatch : null) ||
      (namedMatch instanceof HTMLElement
        ? ((namedMatch.closest(
            '.formio-component, .form-group, .formio-field'
          ) as HTMLElement | null) ?? namedMatch)
        : null);

    if (!wrapper) return false;

    wrapper.scrollIntoView({ behavior: 'smooth', block: 'center' });
    const target = wrapper.matches(
      'input, select, textarea, button, [role="radio"], [tabindex]'
    )
      ? wrapper
      : wrapper.querySelector<HTMLElement>(
          'input:not([type="hidden"]), select, textarea, button, [role="radio"], [tabindex]'
        );

    if (target instanceof HTMLElement) {
      target.focus();
    } else if (comp && typeof comp.focus === 'function') {
      try {
        comp.focus();
      } catch {
        wrapper.setAttribute('tabindex', '-1');
        wrapper.focus();
      }
    } else {
      wrapper.setAttribute('tabindex', '-1');
      wrapper.focus();
    }

    return true;
  }

  function applyPendingFocus() {
    const req = pendingFocus.value;
    if (!req) return;

    if (tryFocusField(req.substepKey, req.fieldKey)) {
      pendingFocus.value = null;
      // Keep top-scroll suppressed briefly so smooth focus-scroll wins.
      suppressAutoScrollUntil = Date.now() + 600;
    }
  }

  function requestFocusField(substepKey: string, fieldKey: string) {
    // Suppress automatic top-scroll while cross-step navigation settles.
    suppressAutoScrollUntil = Date.now() + 2000;
    pendingFocus.value = { substepKey, fieldKey };
  }

  function goToField(substepKey: string, fieldKey: string) {
    requestFocusField(substepKey, fieldKey);
    window.wizardUpdateSidebar?.(substepKey, props.activeStep);
    nextTick(() => applyPendingFocus());
  }

  // substep validation — exposed as window.wizardValidateStep
  function validateSubstep(substepKey: string): boolean {
    const parentStep = resolveParentStepKey(substepKey);
    if (!parentStep || parentStep !== props.activeStep) return true;
    if (
      wizardStateStore.orchestrationMode === 'active' &&
      substepKey === 'form-full-review'
    ) {
      // This panel is validated by CHEFS against its rendered required
      // answers. Generic Form.io input validation cannot mark it reviewed.
      return statusMap[substepKey] === 'completed';
    }

    const el = stepEls[parentStep];
    const formio = el?.formioInstance;
    if (!formio || typeof formio.checkValidity !== 'function') return true;

    const checkValidity = () => {
      const data = formio.submission?.data ?? formio.data ?? {};
      if (!formio.checkValidity(data, true)) return false;
      if (wizardStateStore.isCompletionBlocked(substepKey)) {
        // Next can run before Form.io emits the change for a new answer.
        captureForNavigation();
      }
      return !wizardStateStore.isCompletionBlocked(substepKey);
    };

    try {
      const isValid = checkValidity();
      window.wizardSetStepStatus?.(
        substepKey,
        isValid ? 'completed' : 'error',
        parentStep
      );
      if (!isValid) {
        formio.once?.('change', () => {
          if (wizardActiveSubstep.value !== substepKey) return;
          const stillValid = checkValidity();
          window.wizardSetStepStatus?.(
            substepKey,
            stillValid ? 'completed' : 'error',
            parentStep
          );
        });
      }

      return isValid;
    } catch {
      return true;
    }
  }

  // ── Container ref callback ─────────────────────────────────────────────────
  function setContainer(stepKey: string, el: HTMLElement | null) {
    containers[stepKey] = el;
  }

  function collectDescendantKeys(component: any, out: Set<string>): void {
    if (!component || typeof component !== 'object') return;
    if (typeof component.key === 'string' && component.key.length > 0) {
      out.add(component.key);
    }
    const children = Array.isArray(component.components)
      ? component.components
      : [];
    for (const child of children) collectDescendantKeys(child, out);
  }

  function deriveCaptureShape(formioInstance: any): StepCaptureShape {
    const containerKeys = new Set<string>();
    const containerFieldKeys: Record<string, Set<string>> = {};
    const rootComponents = Array.isArray(formioInstance?.component?.components)
      ? formioInstance.component.components
      : [];

    for (const comp of rootComponents) {
      if (
        comp?.type !== 'container' ||
        typeof comp?.key !== 'string' ||
        !comp.key
      )
        continue;
      containerKeys.add(comp.key);
      const keys = new Set<string>();
      const children = Array.isArray(comp.components) ? comp.components : [];
      for (const child of children) collectDescendantKeys(child, keys);
      keys.delete(comp.key);
      containerFieldKeys[comp.key] = keys;
    }

    return { containerKeys, containerFieldKeys };
  }

  function isOwnContainerField(stepKey: string, key: string): boolean {
    const shape = stepCaptureShapes[stepKey];
    if (!shape) return false;
    for (const fieldKeys of Object.values(shape.containerFieldKeys)) {
      if (fieldKeys.has(key)) return true;
    }
    return false;
  }

  // avoid mirroring nested container fields to top-level aliases.
  function normalizeContainerCapture(
    stepKey: string,
    ownData: Record<string, any>
  ): void {
    const shape = stepCaptureShapes[stepKey];
    if (!shape || shape.containerKeys.size === 0) return;

    for (const containerKey of shape.containerKeys) {
      const fieldKeys =
        shape.containerFieldKeys[containerKey] ?? new Set<string>();
      const containerObj =
        ownData[containerKey] && typeof ownData[containerKey] === 'object'
          ? ownData[containerKey]
          : {};

      for (const fieldKey of fieldKeys) {
        if (!Object.prototype.hasOwnProperty.call(ownData, fieldKey)) continue;

        const topValue = ownData[fieldKey];
        const nestedValue = containerObj[fieldKey];
        const nestedMissing =
          nestedValue === undefined ||
          nestedValue === null ||
          nestedValue === '';

        if (nestedMissing) containerObj[fieldKey] = topValue;
        delete ownData[fieldKey];
      }

      ownData[containerKey] = containerObj;
    }
  }

  // ── Script loader ─────────────────────────────────────────────────────────
  function injectChefsStyles(el: HTMLElement | null) {
    if (!el) return;
    const shadowRoot = (el as any).shadowRoot as ShadowRoot | null;
    if (
      !shadowRoot ||
      shadowRoot.querySelector('link[data-chefs-app-styles]')
    ) {
      return;
    }

    const link = document.createElement('link');
    link.setAttribute('data-chefs-app-styles', 'true');
    link.rel = 'stylesheet';
    link.href = chefsFormStylesUrl;
    shadowRoot.appendChild(link);
  }

  function loadWebComponentScript(baseUrl: string): Promise<void> {
    const scriptSrc = `${baseUrl}/embed/chefs-form-viewer.min.js`;
    if (
      document.querySelector<HTMLScriptElement>(`script[src="${scriptSrc}"]`)
    ) {
      return Promise.resolve();
    }
    return new Promise((resolve, reject) => {
      const script = document.createElement('script');
      script.src = scriptSrc;
      script.onload = () => resolve();
      script.onerror = () =>
        reject(new Error(`Failed to load CHEFS script from ${scriptSrc}`));
      document.head.appendChild(script);
    });
  }

  // ── Initialize a single step's form ───────────────────────────────────────
  // Serializes chefs-form-viewer asset loading across steps: the vendor's
  // shared asset cache doesn't dedupe concurrent requests from multiple
  // instances, causing intermittent net::ERR_ABORTED / failed loads when
  // several steps initialize close together (e.g. right after resume hydration).
  let assetLoadChain: Promise<void> = Promise.resolve();
  function enqueueAssetLoad(task: () => Promise<void>): Promise<void> {
    const run = assetLoadChain.then(task, task);
    assetLoadChain = run.then(
      () => undefined,
      () => undefined
    );
    return run;
  }

  /** Marks a step as ready to display and notifies the parent (used to gate
   * sidebar/nav visibility until the resumed step's own form has loaded). */
  function markStepReady(stepKey: string) {
    stepStates[stepKey] = 'ready';
    emit('step-ready', stepKey);
  }

  async function initStep(stepKey: string, _retryCount = 0) {
    if (unmounted) return;
    teardownStep(stepKey);
    stepStates[stepKey] = 'loading';
    stepErrors[stepKey] = '';

    const rt = getRuntime(stepKey);
    rt.formReady = false;

    try {
      // Fetch the short-lived gateway JWT + resolved form GUID from the backend.
      const { token, formId, baseUrl } =
        await chefsService.getAuthToken(stepKey);

      // Bail if the component was destroyed while awaiting the token.
      if (unmounted) return;

      await loadWebComponentScript(baseUrl);

      await nextTick();

      const container = containers[stepKey];
      if (!container) throw new Error('Mount point not found');

      container.innerHTML = '';

      window.staticBaseUrl = `${window.location.origin}${import.meta.env.BASE_URL}`;

      const el = document.createElement('chefs-form-viewer') as any;
      el.setAttribute('form-id', formId);
      el.setAttribute('auth-token', token);
      el.setAttribute('base-url', baseUrl);
      el.setAttribute('isolate-styles', 'false');

      if (rt.submissionId) {
        el.setAttribute('submission-id', rt.submissionId);
        el.setAttribute('read-only', props.readOnly ? 'true' : 'false');
      }

      stepEls[stepKey] = el;

      el.addEventListener('formio:submitDone', (e: CustomEvent) =>
        handleSubmitDone(stepKey, e)
      );
      el.addEventListener('formio:error', (e: CustomEvent) => {
        const currentSubstep = wizardActiveSubstep.value;
        if (resolveParentStepKey(currentSubstep) === stepKey) {
          window.wizardSetStepStatus?.(currentSubstep, 'error', stepKey);
        }
        emit('form-error', e.detail);
      });

      await customElements.whenDefined('chefs-form-viewer');

      rt.readyTimer = setTimeout(() => {
        markStepReady(stepKey);
      }, 15000);

      el.addEventListener(
        'formio:ready',
        () => {
          injectChefsStyles(el);
          if (rt.readyTimer) {
            clearTimeout(rt.readyTimer);
            rt.readyTimer = null;
          }
          rt.readyTimer = setTimeout(() => {
            rt.readyTimer = null;
            markStepReady(stepKey);
          }, 500);

          // Set data.currentStep and data.currentSubstep so CHEFS onChange guards work.
          try {
            if (el.formioInstance?.data !== undefined) {
              // On cached form loads, formio:ready can fire before the
              // component tree has built its default data object.  In that
              // case we defer injection until the data object is populated.
              const injectData = () => {
                stepCaptureShapes[stepKey] = deriveCaptureShape(
                  el.formioInstance
                );

                // Snapshot own keys BEFORE injecting cross-step data.
                stepOwnedKeys[stepKey] = new Set(
                  Object.keys(el.formioInstance.data)
                );

                // Build injectedKeys from OTHER steps only.  If we include
                // the current step's own stored keys, captureStepData will
                // treat conditional / late-appearing fields as "injected"
                // and skip them — causing data loss on auto-save.  Include
                // container children too: accumulatedData exposes them flat,
                // so e.g. assets' realProperty.realPropertyEntries arrives
                // here as top-level realPropertyEntries.
                stepInjectedKeys[stepKey] =
                  wizardDataStore.keysHeldByOtherSteps(stepKey);

                // Read fresh here (not captured before the deferred wait above)
                // so a hydration fetch that finishes while we waited for the
                // change event isn't missed.
                const accumulated = formInjectionData();
                if (Object.keys(accumulated).length > 0) {
                  mergeIntoFormData(el.formioInstance.data, accumulated);
                }
                syncFormNavigationContext();
                void loadCourtLocations(stepKey, el);
              };

              if (Object.keys(el.formioInstance.data).length === 0) {
                // Form component tree not ready yet — wait for the first
                // change event which signals that default data is populated.
                // Schemas with no input components (e.g. static/instructional
                // steps like Filing Instructions) never fire that change
                // event at all, so also fall back to injecting unconditionally
                // after a short bounded wait — otherwise injection never runs.
                let injected = false;
                const runInjectOnce = () => {
                  if (injected || unmounted) return;
                  injected = true;
                  el.formioInstance?.off?.('change', onceChange);
                  clearTimeout(injectFallbackTimer);
                  injectData();
                };
                const onceChange = () => runInjectOnce();
                el.formioInstance.on?.('change', onceChange);
                const injectFallbackTimer = setTimeout(runInjectOnce, 500);
              } else {
                injectData();
              }
            }
          } catch {
            /* ignore — non-critical */
          }

          // pre-qualifying survey schema flips data.showStepFunction = true on its final "Next" button to signal the host app should move
          if (isSurveyStep(stepKey)) {
            try {
              el.formioInstance?.on?.('change', () => {
                if (el.formioInstance?.data?.showStepFunction === true) {
                  emit('survey-complete');
                }
              });
            } catch {
              /* ignore — non-critical */
            }
          }

          applyPendingFocus();
        },
        { once: true }
      );

      // Queue this step's DOM attachment + load behind any earlier step still
      // loading, and hold the queue until this one finishes (ready, error, or
      // timeout) before letting the next queued step start its own. The
      // element must not be appended to the DOM (which connects the custom
      // element and starts its own internal asset fetching) until its turn -
      // appending it early defeats the queue entirely.
      await enqueueAssetLoad(
        () =>
          new Promise<void>((resolve) => {
            let settled = false;
            const settle = () => {
              if (settled) return;
              settled = true;
              resolve();
            };
            el.addEventListener('formio:ready', settle, { once: true });
            el.addEventListener('formio:error', settle, { once: true });
            setTimeout(settle, 15000);
            container.appendChild(el);
            el.load();
          })
      );

      // Capture this step's own data into the shared store on every change.
      el.addEventListener('formio:change', (e: CustomEvent) => {
        if (unmounted) return;
        const gateActive = wizardStateStore.orchestrationMode === 'active';
        const canSave =
          rt.formReady &&
          autoSaveEnabled.value &&
          !props.readOnly &&
          (!gateActive || stepKey === props.activeStep) &&
          visitedSteps.has(stepKey);
        // New mode commits current form answers before autosave is enabled,
        // once the form owns its hydrated keys. Ignore stale hidden forms.
        const canCapture = gateActive
          ? stepEls[stepKey] === el &&
            stepKey === props.activeStep &&
            hydrationDone.value &&
            !props.readOnly &&
            stepOwnedKeys[stepKey]
          : canSave;
        if (canCapture) {
          try {
            captureStepData(stepKey, gateActive ? undefined : e.detail);
          } catch {
            /* ignore */
          }
        }
        if (canSave) {
          markStepDirty(stepKey);
          scheduleAutoSave(stepKey);

          // Refresh the saved position on every real change, not just when
          // sidebar nav state changes - while on the survey, activeStep/
          // navState never change (single step, no sidebar), so the position
          // watcher below never fires unless we also hook it in here.
          persistHostWizardState();
          scheduleAutoSave(getStateCarrierStepKey());
        }
        if (
          isSurveyStep(stepKey) &&
          el.formioInstance?.data?.showStepFunction === true
        ) {
          emit('survey-complete');
        }
      });

      if (props.autoSaveThrottle > 0 && !props.readOnly) {
        setTimeout(() => {
          rt.formReady = true;
          catchUpAutoSave(stepKey);
        }, 2000);
      }
    } catch (err: any) {
      // Retry on 429 (rate limit) with exponential backoff — up to 3 attempts.
      const status = err?.response?.status ?? err?.status;
      if (status === 429 && _retryCount < 3 && !unmounted) {
        const delay = Math.min(2000 * Math.pow(2, _retryCount), 10000);
        await new Promise((r) => setTimeout(r, delay));
        if (!unmounted) {
          return initStep(stepKey, _retryCount + 1);
        }
        return;
      }
      stepErrors[stepKey] =
        err?.response?.data?.message ?? err?.message ?? 'Unknown error.';
      stepStates[stepKey] = 'error';
    }
  }

  // ── Capture a step's own data into the store ───────────────────────────────
  const warnedSkippedKeys = new Set<string>();
  function warnSkippedDynamicKey(stepKey: string, key: string) {
    const id = `${stepKey}:${key}`;
    if (warnedSkippedKeys.has(id)) return;
    warnedSkippedKeys.add(id);
    console.warn(
      `[wizard] ${stepKey}: not claiming "${key}" — already held by another step`
    );
  }

  function captureStepData(stepKey: string, detail?: any) {
    if (unmounted) return;
    const el = stepEls[stepKey];
    if (!el?.formioInstance?.data) return;

    // Prefer Form.io canonical change payload when present.
    const sourceData = sanitizeStepDataForSave(
      stepKey,
      getSurveyStepKey(),
      detail?.data && typeof detail.data === 'object'
        ? (detail.data as Record<string, any>)
        : (el.formioInstance.data as Record<string, any>)
    );

    const sanitizedSourceData = sanitizeStepDataForSave(
      stepKey,
      getSurveyStepKey(),
      sourceData
    );

    const ownKeys = stepOwnedKeys[stepKey];
    const injectedKeys = stepInjectedKeys[stepKey] ?? new Set<string>();
    if (ownKeys) {
      const ownData: Record<string, any> = {};
      let heldElsewhere: Set<string> | null = null;
      for (const [key, value] of Object.entries(sanitizedSourceData)) {
        if (CAPTURE_EXCLUDED_KEYS.has(key) || key.startsWith('_')) continue;

        if (ownKeys.has(key)) {
          ownData[key] = value;
          continue;
        }

        if (injectedKeys.has(key)) continue;

        // Flat alias of one of this step's own container fields (injected
        // back via accumulatedData's flattening). The container holds the
        // real value, so let normalizeContainerCapture handle it without
        // marking the stale alias as owned.
        if (isOwnContainerField(stepKey, key)) {
          ownData[key] = value;
          continue;
        }

        // Dynamic field created after ready. Don't claim keys another step
        // already holds — that's cross-step data that reached this form
        // after injection, and claiming it would freeze a stale copy.
        heldElsewhere ??= wizardDataStore.keysHeldByOtherSteps(stepKey);
        if (heldElsewhere.has(key)) {
          injectedKeys.add(key);
          stepInjectedKeys[stepKey] = injectedKeys;
          warnSkippedDynamicKey(stepKey, key);
          continue;
        }
        ownKeys.add(key);
        ownData[key] = value;
      }

      normalizeContainerCapture(stepKey, ownData);

      wizardDataStore.setStepData(stepKey, ownData);
    } else {
      // Snapshot not yet available (change fired before ready — unlikely).
      const fallback = { ...sanitizedSourceData };
      normalizeContainerCapture(stepKey, fallback);
      wizardDataStore.setStepData(stepKey, fallback);
    }
    if (stepKey === props.activeStep) syncApplicantProjection(stepKey);
  }

  // ── Sync cross-step data into an already-loaded step ────────────────────────
  // Called whenever the user navigates back to a step they've already visited.
  // Updates only the injected (non-owned) fields so shared data like deceasedName
  // reflects any changes made in other steps since the form was first loaded.
  function syncCrossStepData(stepKey: string) {
    const el = stepEls[stepKey];
    const ownKeys = stepOwnedKeys[stepKey];
    if (!el?.formioInstance?.data || !ownKeys) return;
    try {
      const accumulated = formInjectionData();
      const injectedKeys =
        stepInjectedKeys[stepKey] ?? (stepInjectedKeys[stepKey] = new Set());
      let hasChanges = false;
      for (const [key, value] of Object.entries(accumulated)) {
        if (
          !ownKeys.has(key) &&
          mergeIntoFormData(el.formioInstance.data, { [key]: value })
        ) {
          // Keep late-synced keys marked as injected so captureStepData does not
          // treat them as dynamic step-owned fields on future changes.
          injectedKeys.add(key);
          hasChanges = true;
        }
      }
      if (!hasChanges) return;
      // Re-run Form.io logic triggers so review-table scripts recompute using
      // freshly synced cross-step data.
      syncApplicantProjection(stepKey);
      recalculateForm(el.formioInstance);
      // redraw() re-renders all components including fieldset legends, panel titles,
      // and HTML content components that use {{ data.xxx }} template expressions.
      // triggerChange() alone only recalculates computed values, not static DOM.
      el.formioInstance.redraw?.();
    } catch {
      /* ignore — non-critical */
    }
  }

  function formInjectionData() {
    const data = wizardDataStore.accumulatedData;
    // Form.io mutates injected containers in place. In active mode those
    // writes must not bypass the canonical capture and Gate pipeline.
    return wizardStateStore.orchestrationMode === 'active'
      ? (JSON.parse(JSON.stringify(data)) as typeof data)
      : data;
  }

  function syncApplicantProjection(stepKey: string) {
    const formio = stepEls[stepKey]?.formioInstance;
    const data = formio?.data;
    const projection = wizardStateStore.applicantProjection;
    if (!data || !projection) return;
    const { applicantName, applicantNameSelection } = projection;
    if (applicantName !== undefined) data.applicantName = applicantName;
    if (applicantNameSelection !== undefined) {
      data.applicantNameSelection = applicantNameSelection;
    }
    const applicant = data.applicant;
    if (!applicant) return;
    if (stepKey === APPLICANT_STEP) {
      // CHEFS calculates the local name from its radio. Clear the source
      // before it can restore a removed applicant on the next change.
      if (applicantNameSelection === '' && applicant.applicantNameSelection) {
        formio.getComponent?.('applicantNameSelection')?.setValue?.('', {
          noValidate: true,
        });
        applicant.applicantNameSelection = '';
      }
      return;
    }
    if (applicantName !== undefined) applicant.applicantName = applicantName;
    if (applicantNameSelection !== undefined) {
      applicant.applicantNameSelection = applicantNameSelection;
    }
  }

  function captureForNavigation() {
    if (
      hydrationDone.value &&
      !props.readOnly &&
      stepOwnedKeys[props.activeStep]
    ) {
      captureStepData(props.activeStep);
    }
  }

  function syncFormNavigationContext() {
    for (const [stepKey, el] of Object.entries(stepEls)) {
      if (el?.formioInstance?.data === undefined) continue;
      const data = el.formioInstance.data;
      Object.defineProperties(data, {
        currentStep: {
          configurable: true,
          enumerable: true,
          get: () => props.activeStep,
          set: () => undefined,
        },
        currentSubstep: {
          configurable: true,
          enumerable: true,
          get: () => wizardActiveSubstep.value,
          set: () => undefined,
        },
      });
      if (stepKey === props.activeStep) {
        syncApplicantProjection(stepKey);
        recalculateForm(el.formioInstance);
        el.formioInstance.redraw?.();
      }
    }
  }

  // ── Activate a step (init on first visit, show on subsequent visits) ───────
  async function activateStep(stepKey: string) {
    if (!props.stepKeys.includes(stepKey)) return;
    visitedSteps.add(stepKey);

    // Wait for hydration to finish so forms are seeded with persisted data.
    if (!hydrationDone.value) {
      const stop = watch(hydrationDone, (done) => {
        if (done) {
          stop();
          // The active step may have moved on (e.g. resume state restored
          // after this stale queued call) - skip, its own activateStep call
          // will run instead. Prevents two concurrent CHEFS form loads racing
          // and aborting each other's shared asset requests.
          if (stepKey !== props.activeStep) return;
          activateStep(stepKey);
        }
      });
      return;
    }

    if (!initializedSteps.has(stepKey)) {
      // Bring derived Step 5 data and visibility up to date before this step
      // reads the shared data (the watcher alone would run after it).
      reconcileNoticeState();
      // Add to set first so Vue renders the container div, then init
      initializedSteps.add(stepKey);
      await initStep(stepKey);
    } else {
      reconcileNoticeState();
      // Already initialized — sync any cross-step fields that changed since last visit.
      syncCrossStepData(stepKey);
    }
  }

  // ── Submit handler ────────────────────────────────────────────────────────
  function handleSubmitDone(stepKey: string, e: CustomEvent) {
    if (unmounted) return;
    const submission = e.detail?.submission;
    const newId: string | undefined = submission?.id ?? submission?._id;
    if (!newId) return;
    const rt = getRuntime(stepKey);
    rt.submissionId = newId;

    if (
      wizardStateStore.orchestrationMode !== 'active' ||
      stepKey === props.activeStep
    )
      captureStepData(stepKey);

    emit('saved', stepKey, newId);
    emit('submitted', stepKey, newId);
  }

  // ── Auto-save ─────────────────────────────────────────────────────────────
  // If the user finishes interacting before rt.formReady/autoSaveEnabled flip
  // true, no later formio:change event exists to trigger a save - nothing
  // "catches up" without this, until the user navigates away and forces a
  // flush. Called once both gates are open for a step to capture+save
  // whatever was entered during the grace period.
  function catchUpAutoSave(stepKey: string) {
    if (unmounted || props.readOnly || !visitedSteps.has(stepKey)) return;
    if (
      wizardStateStore.orchestrationMode === 'active' &&
      stepKey !== props.activeStep
    )
      return;
    const rt = getRuntime(stepKey);
    if (!rt.formReady || !autoSaveEnabled.value) return;
    captureStepData(stepKey);
    markStepDirty(stepKey);
    scheduleAutoSave(stepKey);
    persistHostWizardState();
    scheduleAutoSave(getStateCarrierStepKey());
  }

  function scheduleAutoSave(stepKey: string) {
    if (unmounted || props.readOnly || !visitedSteps.has(stepKey)) return;
    const rt = getRuntime(stepKey);
    if (rt.debounceTimer) clearTimeout(rt.debounceTimer);
    rt.debounceTimer = setTimeout(() => {
      rt.debounceTimer = null;
      void enqueueStepSave(stepKey).catch(() => undefined);
    }, props.autoSaveThrottle);
  }

  /** Resolves once props.submissionPublicId becomes truthy - used so the very
   * first autosave (which triggers draft creation) actually completes its own
   * save instead of assuming a retry that nothing implements. */
  function waitForSubmissionId(): Promise<string> {
    if (props.submissionPublicId)
      return Promise.resolve(props.submissionPublicId);
    return new Promise((resolve) => {
      const stop = watch(
        () => props.submissionPublicId,
        (id) => {
          if (id) {
            stop();
            resolve(id);
          }
        }
      );
    });
  }

  function markStepDirty(stepKey: string) {
    const rt = getRuntime(stepKey);
    rt.changeVersion += 1;
    rt.dirty = true;
  }

  async function performAutoSave(stepKey: string, targetVersion: number) {
    if (unmounted) return;
    const rt = getRuntime(stepKey);

    try {
      if (wizardStateStore.orchestrationMode !== 'active')
        captureStepData(stepKey);

      let submissionId = props.submissionPublicId;
      if (!submissionId) {
        // No submission yet — ask the parent to create one, then wait for it
        // and complete this save ourselves (nothing else retries it).
        emit('needs-submission', stepKey);
        submissionId = await waitForSubmissionId();
      }

      if (unmounted) return;
      const stepPayload = wizardDataStore.getStepData(stepKey);
      await chefsService.upsertStepData(submissionId, stepKey, {
        formId: stepKey,
        data: JSON.stringify(stepPayload),
      });
      rt.savedVersion = Math.max(rt.savedVersion, targetVersion);
      rt.dirty = rt.changeVersion > rt.savedVersion;
      emit('saved', stepKey, submissionId);
    } catch (err) {
      rt.dirty = true;
      console.warn(
        `[StepFormViewer] auto-save failed for step "${stepKey}":`,
        err
      );
      throw err;
    }
  }

  function enqueueStepSave(stepKey: string): Promise<void> {
    if (unmounted || props.readOnly || !visitedSteps.has(stepKey)) {
      return Promise.resolve();
    }
    const rt = getRuntime(stepKey);
    if (!rt.dirty) return rt.saveChain;
    const targetVersion = rt.changeVersion;
    const save = rt.saveChain.then(
      () => performAutoSave(stepKey, targetVersion),
      () => performAutoSave(stepKey, targetVersion)
    );
    rt.saveChain = save.catch(() => undefined);
    return save;
  }

  // Immediately save a step's data, bypassing the auto-save debounce — used
  // when navigating away (Next/Previous/direct sidebar click)
  function flushSaveStep(
    substepKey: string,
    sourceStepKey?: string
  ): Promise<void> {
    const parentStep = resolveParentStepKey(substepKey);
    if (!parentStep || props.readOnly) return Promise.resolve();
    if (
      wizardStateStore.orchestrationMode === 'active' &&
      parentStep !== props.activeStep
    )
      return Promise.resolve();
    const sourceRoot = sourceStepKey
      ? resolveParentStepKey(sourceStepKey)
      : parentStep;
    if (sourceRoot && sourceRoot !== parentStep) return Promise.resolve();
    visitedSteps.add(parentStep);
    captureStepData(parentStep);
    markStepDirty(parentStep);
    const rt = getRuntime(parentStep);
    if (rt?.debounceTimer) {
      clearTimeout(rt.debounceTimer);
      rt.debounceTimer = null;
    }
    return enqueueStepSave(parentStep);
  }

  // ── Per-step teardown ─────────────────────────────────────────────────────
  function teardownStep(stepKey: string) {
    const rt = stepRuntime[stepKey];
    if (!rt) return;
    if (rt.readyTimer) {
      clearTimeout(rt.readyTimer);
      rt.readyTimer = null;
    }
    if (rt.debounceTimer) {
      clearTimeout(rt.debounceTimer);
      rt.debounceTimer = null;
    }
  }

  // ── Derive notice-dependent state from data ────────────────────────────────
  // Whether anyone needs notice is decided by the Notify/Assets CHEFS scripts,
  // which only run while their step is open. Mirror it here so the sidebar and
  // forms (P2, P9) stay correct after the related people change, even when the
  // user resumes straight on a later step.
  function reconcileNoticeState() {
    // Rebuild the recipient list from the current data first (the Notify
    // CHEFS script only runs while that step is open), then derive
    // visibility from the result rather than from possibly stale copies.
    const rows = props.readOnly ? null : syncNotifyPeopleRows();

    const data = wizardDataStore.accumulatedData;
    const { hasRecipients, hasMinorOrIncapable } =
      summarizeNotifyRecipients(data);
    const hasRows = rows
      ? rows.length > 0
      : Array.isArray(data.notifyPeopleData) &&
        data.notifyPeopleData.length > 0;
    const assetsReady =
      data.q42CanIdentifyAssets === 'yes' || data.q42CanIdentifyAssets === 'no';

    wizardStateStore.setSubstepVisibilityOverride(
      'form-preview-p9',
      assetsReady && hasRows
    );

    // The Notify review script only shows these once the step has been valid
    // (form-tell-people visible), so use that as the gate for showing them.
    const notifyReviewed =
      !wizardStateStore.isSubstepHidden('form-tell-people');
    if (notifyReviewed || !hasRecipients) {
      wizardStateStore.setSubstepVisibilityOverride(
        'form-preview-p1',
        notifyReviewed && hasRecipients
      );
      wizardStateStore.setSubstepVisibilityOverride(
        'form-notify-people',
        notifyReviewed && hasRecipients
      );
    }
    if (notifyReviewed || !hasMinorOrIncapable) {
      wizardStateStore.setSubstepVisibilityOverride(
        'form-preview-pgt',
        notifyReviewed && hasMinorOrIncapable
      );
    }

    // Mirror the Notify People table check: while any recipient row is
    // incomplete the step is not complete and later steps stay locked. The
    // lock is re-applied on every pass (idempotent) because other scripts
    // can lift it.
    if (rows) {
      const blocked = rows.length > 0 && !rows.every(isNotifyRowComplete);
      if (blocked) {
        wizardStateStore.banPathwayAfter('form-notify-people', true);
        for (const key of ['form-notify-people', 'form-tell-people']) {
          if (wizardStateStore.statusMap[key] === 'completed') {
            wizardStateStore.setStepStatus(key, 'incomplete');
          }
        }
      } else if (notifyPathwayBlocked) {
        wizardStateStore.banPathwayAfter('form-notify-people', false);
      }
      notifyPathwayBlocked = blocked;
    }
  }

  let notifyPathwayBlocked = false;

  watch(
    [
      () => wizardStateStore.applicantName,
      () => wizardStateStore.applicantProjection?.applicantNameSelection,
    ],
    ([name, selection], [previous]) => {
      if (unmounted || name === undefined) return;
      if (props.activeStep !== APPLICANT_STEP) {
        syncApplicantProjection(props.activeStep);
      }
      if (props.readOnly) return;
      const raw = wizardDataStore.stepData[APPLICANT_STEP];
      if (!raw) return;
      const applicant = raw.applicant ?? raw;
      const selectionCleared =
        selection === '' && applicant.applicantNameSelection;
      const persistedName = applicant.applicantName ?? raw.applicantName;
      if (
        !selectionCleared &&
        (name === previous ||
          (previous === undefined && name === persistedName))
      )
        return;
      // The applicant form need not be mounted (or even visited this session).
      visitedSteps.add(APPLICANT_STEP);
      markStepDirty(APPLICANT_STEP);
      if (autoSaveEnabled.value) scheduleAutoSave(APPLICANT_STEP);
    },
    { flush: 'sync' }
  );

  /**
   * Writes the freshly built recipient list into every step that holds a
   * notifyPeople container (a step other than Notify can end up with its own
   * stale copy, which would win in the accumulated data), plus any live form.
   * Returns the list, or null when there isn't enough data to derive it.
   */
  function syncNotifyPeopleRows() {
    const notifyStepKey = 'form-notify';
    if (!props.stepKeys.includes(notifyStepKey)) return null;
    const data = wizardDataStore.accumulatedData;
    // Until the people/applicant answers exist there is nothing to derive from;
    // don't wipe a saved list because of a partially hydrated store.
    if (!data.applicant && !data.spouse && !data.child) return null;

    const holders = Object.keys(wizardDataStore.stepData).filter(
      (key) => wizardDataStore.stepData[key]?.notifyPeople
    );
    if (!holders.includes(notifyStepKey)) holders.push(notifyStepKey);

    const existing =
      wizardDataStore.getStepData(notifyStepKey).notifyPeople
        ?.notifyPeopleData ?? data.notifyPeopleData;
    const next = buildNotifyPeopleRows(data, existing);
    const serialized = JSON.stringify(next);

    for (const stepKey of holders) {
      const stepData = wizardDataStore.getStepData(stepKey);
      const live = stepEls[stepKey]?.formioInstance?.data?.notifyPeople;
      const storedStale =
        JSON.stringify(stepData.notifyPeople?.notifyPeopleData ?? []) !==
          serialized &&
        !(
          stepKey === notifyStepKey &&
          next.length === 0 &&
          !stepData.notifyPeople
        );
      const liveStale =
        !!live && JSON.stringify(live.notifyPeopleData ?? []) !== serialized;
      if (!storedStale && !liveStale) continue;

      if (storedStale) {
        wizardDataStore.setStepData(stepKey, {
          ...stepData,
          notifyPeople: { ...stepData.notifyPeople, notifyPeopleData: next },
        });
      }
      if (liveStale) {
        live.notifyPeopleData = JSON.parse(serialized);
        recalculateForm(stepEls[stepKey].formioInstance);
      }
      visitedSteps.add(stepKey);
      markStepDirty(stepKey);
      scheduleAutoSave(stepKey);
    }
    return next;
  }

  watch(
    [
      hydrationDone,
      () => wizardDataStore.accumulatedData,
      () => wizardStateStore.isSubstepHidden('form-tell-people'),
      () => Object.keys(wizardStateStore.disabledMap).length,
      () => wizardStateStore.statusMap['form-notify-people'],
    ],
    () => {
      if (hydrationDone.value && !unmounted) reconcileNoticeState();
    },
    { immediate: true }
  );

  // ── Watch active step ─────────────────────────────────────────────────────
  // On navigation away, do a final capture of the departing step's data.
  // This catches calculated values (e.g. deceasedDateOfDeathPlus4) that Form.io
  // computes asynchronously via JS triggers — they may settle AFTER the last
  // formio:change event fires, so formio:change alone can miss them.
  watch(
    () => props.activeStep,
    (newStep, oldStep) => {
      if (oldStep && oldStep !== newStep && autoSaveEnabled.value) {
        if (wizardStateStore.orchestrationMode !== 'active')
          captureStepData(oldStep);
        markStepDirty(oldStep);
        void enqueueStepSave(oldStep).catch(() => undefined);
      }
      activateStep(newStep);
      if (isSurveyStep(newStep) && oldStep && oldStep !== newStep) {
        const el = stepEls[getSurveyStepKey()];
        try {
          if (el?.formioInstance?.data?.showSurvey2 === 'hide') {
            el.formioInstance.data.showSurvey2 = '';
            el.formioInstance.data.showStepFunction = false;
            recalculateForm(el.formioInstance);
            el.formioInstance.redraw?.();
          }
        } catch {
          /* ignore — non-critical */
        }
      }
      syncFormNavigationContext();

      if (oldStep && oldStep !== newStep && shouldAutoScrollToTop()) {
        scrollToTop();
      }
      nextTick(() => applyPendingFocus());
    },
    { immediate: true }
  );

  // ── Sync data.currentSubstep when substep changes within the same step ────
  // Needed for multi-panel forms (e.g. step3 with spouse/children/creditors)
  watch(wizardActiveSubstep, (substep) => {
    const parentStep = resolveParentStepKey(substep);
    if (!parentStep || parentStep !== props.activeStep) return;
    try {
      if (stepEls[parentStep]?.formioInstance?.data !== undefined) {
        syncFormNavigationContext();
        if (shouldAutoScrollToTop()) {
          scrollToTop();
        }
        nextTick(() => applyPendingFocus());
      }
    } catch {
      /* ignore */
    }
  });

  // ── Persist host wizard state (activeStep/substep/nav/status/disabled) ────
  // onto the carrier step's own data whenever it changes, so it round-trips
  // through the normal per-step save API instead of localStorage.
  watch(
    [
      () => props.activeStep,
      wizardActiveSubstep,
      () => wizardStateStore.navState,
      statusMap,
      () => wizardStateStore.disabledMap,
    ],
    () => {
      if (!autoSaveEnabled.value || props.readOnly) return;
      persistHostWizardState();
      scheduleAutoSave(getStateCarrierStepKey());
    },
    { deep: true }
  );

  // ── Validate all steps ─────────────────────────────────────────────────────
  function validateAllSteps(): { valid: boolean; failedSteps: string[] } {
    const failedSteps: string[] = [];

    for (const stepKey of props.stepKeys) {
      if (isSurveyStep(stepKey)) continue;

      const el = stepEls[stepKey];
      const formio = el?.formioInstance;
      if (!formio || typeof formio.checkValidity !== 'function') continue;

      try {
        const data = formio.submission?.data ?? formio.data ?? {};
        const isValid = !!formio.checkValidity(data, true);
        if (!isValid) {
          failedSteps.push(stepKey);
        }
      } catch {
        failedSteps.push(stepKey);
      }
    }

    return { valid: failedSteps.length === 0, failedSteps };
  }

  /** Immediately persist every step that has user-entered data. */
  async function flushAllSteps() {
    if (props.readOnly) return;
    const activeStep = props.activeStep;
    if (activeStep && initializedSteps.has(activeStep)) {
      visitedSteps.add(activeStep);
      captureStepData(activeStep);
      markStepDirty(activeStep);
    }
    persistHostWizardState();

    const saves: Promise<void>[] = [];
    for (const stepKey of Object.keys(stepRuntime)) {
      const rt = stepRuntime[stepKey];
      if (!rt) continue;
      if (rt.debounceTimer) {
        clearTimeout(rt.debounceTimer);
        rt.debounceTimer = null;
      }
      if (rt.dirty) saves.push(enqueueStepSave(stepKey));
    }
    const results = await Promise.allSettled(saves);
    const failures = results
      .filter(
        (result): result is PromiseRejectedResult =>
          result.status === 'rejected'
      )
      .map((result) => result.reason);
    if (failures.length) {
      const error = new Error('Unable to save') as Error & {
        errors: unknown[];
      };
      error.errors = failures;
      throw error;
    }
  }

  defineExpose({ validateAllSteps, flushAllSteps, captureForNavigation });

  // ── Lifecycle ───────────────────────────────────────────────────────────────
  onMounted(async () => {
    await hydrateFromPersistedPayload();
    if (unmounted) return;
    hydrationDone.value = true;
    emit('hydration-complete');
    // Allow forms to settle after hydration before enabling auto-save.
    // This prevents preloaded forms from overwriting persisted data
    // with empty/default values during their initial formio:change events.
    autoSaveEnableTimer = setTimeout(() => {
      autoSaveEnableTimer = null;
      if (unmounted) return;
      autoSaveEnabled.value = true;
      // Only the active step - background-preloaded steps the user never
      // touched shouldn't be force-captured/saved this early.
      if (initializedSteps.has(props.activeStep)) {
        catchUpAutoSave(props.activeStep);
      }
      if (
        wizardStateStore.orchestrationMode === 'active' &&
        getRuntime(APPLICANT_STEP).dirty
      )
        scheduleAutoSave(APPLICANT_STEP);
    }, 5000);
    window.wizardGoToField = goToField;
    window.wizardValidateStep = validateSubstep;
    window.wizardSaveStep = flushSaveStep;
    window.wizardFlushAll = flushAllSteps;
    window.wizardGetPersistedPayload = () => buildPersistedPayload();

    // Bridge expected by CHEFS schema scripts in preview/print substeps.
    pdfBridge = createPdfPreviewBridge({
      generate: async (templateKey, submissionData) => {
        const { url } = await reportService.generateReport({
          templateKey,
          submissionData,
        });
        return url;
      },
      // Start from the hydrated store, which covers every step ever
      // persisted for this submission — not just ones mounted this
      // session (background preloading was removed, so on resume only
      // the step(s) actually visited have a live formio instance).
      // Then overlay each currently-mounted step's own live fields so
      // just-typed edits aren't missed while waiting on the store's
      // autosave capture gates.
      resolveSubmissionData: () => {
        const submissionData: Record<string, any> = {
          ...wizardDataStore.accumulatedData,
        };
        for (const [sKey, el] of Object.entries(stepEls)) {
          const formData = el?.formioInstance?.data;
          if (!formData) continue;
          const ownKeys = stepOwnedKeys[sKey];
          if (!ownKeys) continue;
          for (const key of ownKeys) {
            if (key.startsWith('_') || CAPTURE_EXCLUDED_KEYS.has(key)) continue;
            if (formData[key] === undefined) continue;
            // Flat aliases of own container fields can be stale; the
            // container's live children are exposed flat below instead.
            if (isOwnContainerField(sKey, key)) continue;
            submissionData[key] = formData[key];
            const value = formData[key];
            if (
              stepCaptureShapes[sKey]?.containerKeys.has(key) &&
              value &&
              typeof value === 'object' &&
              !Array.isArray(value)
            ) {
              for (const [childKey, childValue] of Object.entries(value)) {
                if (childKey.startsWith('_')) continue;
                if (CAPTURE_EXCLUDED_KEYS.has(childKey)) continue;
                submissionData[childKey] = childValue;
              }
            }
          }
        }
        return applyApplicantProjection(
          submissionData,
          wizardStateStore.applicantProjection
        );
      },
    });

    window.probate = {
      generatePdf: async (
        templateKey: string,
        submissionData: unknown
      ): Promise<string> => {
        const { url } = await reportService.generateReport({
          templateKey,
          submissionData,
        });
        activeBlobUrls.add(url);
        return url;
      },
      downloadPdf: pdfBridge.downloadPdf,
      previewPdf: pdfBridge.previewPdf,
    };
  });

  onUnmounted(() => {
    unmounted = true;

    if (autoSaveEnableTimer) {
      clearTimeout(autoSaveEnableTimer);
      autoSaveEnableTimer = null;
    }

    pendingFocus.value = null;

    delete window.wizardGoToField;
    delete window.wizardValidateStep;
    delete window.wizardSaveStep;
    delete window.wizardFlushAll;
    delete window.wizardGetPersistedPayload;

    activeBlobUrls.forEach((url) => URL.revokeObjectURL(url));
    activeBlobUrls.clear();
    pdfBridge?.dispose();
    pdfBridge = null;

    delete window.probate;

    for (const stepKey of Object.keys(stepRuntime)) {
      teardownStep(stepKey);
    }
  });
</script>

<style scoped>
  .step-form-viewer {
    width: 100%;
    max-width: 100%;
    /* Space for sticky app header so scrollIntoView lands below it */
    scroll-margin-top: 80px;
  }

  .step-form-loading {
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    padding: 3rem;
  }

  .chefs-form-viewer {
    display: block;
    width: 100%;
    max-width: 100%;
  }

  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    padding: 0;
    margin: -1px;
    overflow: hidden;
    clip: rect(0, 0, 0, 0);
    white-space: nowrap;
    border: 0;
  }
</style>
