import { initWizardState } from '@/composables/useWizardState';
import { pinia } from '@/stores/pinia';
import { useRuntimeConfigStore } from '@/stores/RuntimeConfigStore';
import { useWizardDataStore } from '@/stores/WizardDataStore';
import { useWizardStateStore } from '@/stores/WizardStateStore';
import { createPinia, setActivePinia } from 'pinia';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createApp, h, nextTick, ref } from 'vue';
import StepFormViewer from './StepFormViewer.vue';

/**
 * Minimal stand-in for form.io's Webform instance, exposing just enough of
 * the on/off/emit + data contract that StepFormViewer's injectData()/
 * syncCrossStepData() logic depends on.
 */
class FakeFormioInstance {
  data: Record<string, any> = {};
  components: Record<string, any> = {};
  private listeners: Record<string, Array<(detail?: any) => void>> = {};
  getComponent(key: string) {
    return this.components[key];
  }
  get root() {
    return this;
  }
  on(event: string, cb: (detail?: any) => void) {
    (this.listeners[event] ??= []).push(cb);
  }
  off(event: string, cb: (detail?: any) => void) {
    this.listeners[event] = (this.listeners[event] ?? []).filter(
      (f) => f !== cb
    );
  }
  emit(event: string, detail?: any) {
    [...(this.listeners[event] ?? [])].forEach((cb) => cb(detail));
  }
  triggerChange() {
    this.emit('change', { data: this.data });
  }
  redraw() {
    /* no-op */
  }
  checkValidity() {
    return true;
  }
}

/**
 * Fake <chefs-form-viewer> custom element. Unlike the real vendor element,
 * `load()` is a no-op — the test drives `formio:ready` / formio `change`
 * events manually so the exact race being tested is fully deterministic.
 */
class FakeChefsFormViewer extends HTMLElement {
  formioInstance = new FakeFormioInstance();
  load() {
    /* no-op — test drives readiness manually */
  }
}

if (!customElements.get('chefs-form-viewer')) {
  customElements.define('chefs-form-viewer', FakeChefsFormViewer);
}

/**
 * happy-dom throws synchronously ("JavaScript file loading is disabled")
 * when a real <script src> is appended to the document, so
 * loadWebComponentScript()'s own script tag can never load in tests.
 * Swap document.createElement('script') for a plain element that fires
 * whatever `.onload` StepFormViewer assigns as soon as `.src` is set —
 * the custom element itself is already registered above (matching what
 * the real vendor script does as a side effect of loading), so this is
 * enough to unblock initStep()'s `await loadWebComponentScript(...)`.
 */
function stubOutChefsScriptLoading(): void {
  const realCreateElement = document.createElement.bind(document);
  vi.spyOn(document, 'createElement').mockImplementation(
    (tagName: string, options?: ElementCreationOptions) => {
      if (tagName.toLowerCase() !== 'script') {
        return realCreateElement(tagName, options);
      }
      const fake = realCreateElement('div') as unknown as HTMLScriptElement;
      Object.defineProperty(fake, 'src', {
        configurable: true,
        set() {
          queueMicrotask(() => {
            (fake.onload as (() => void) | null)?.();
          });
        },
        get() {
          return '';
        },
      });
      return fake;
    }
  );
}

function makeChefsService(getAllStepData: () => Promise<any[]>) {
  return {
    getAuthToken: vi.fn(async (formKey: string) => ({
      token: 'tok',
      formId: `formid-${formKey}`,
      baseUrl: 'http://fake-chefs.local',
    })),
    getAllStepData: vi.fn(getAllStepData),
  };
}

describe('StepFormViewer cross-step hydration on resume', () => {
  let host: HTMLDivElement;
  let app: ReturnType<typeof createApp> | null = null;

  beforeEach(() => {
    setActivePinia(createPinia());
    initWizardState(
      'form-filing',
      { hiddenSteps: {}, hiddenSubsteps: {} },
      {},
      {}
    );
    stubOutChefsScriptLoading();
    host = document.createElement('div');
    document.body.appendChild(host);
  });

  afterEach(() => {
    vi.restoreAllMocks();
    app?.unmount();
    host.remove();
    app = null;
  });

  function mountViewer(
    chefsService: unknown,
    onHydrationComplete?: () => void,
    courtLocationService?: unknown
  ) {
    app = createApp(StepFormViewer, {
      activeStep: 'form-filing',
      stepKeys: ['survey', 'form-applicant', 'form-filing'],
      surveyStepKey: 'survey',
      submissionPublicId: 'sub-123',
      onHydrationComplete,
    });
    app.config.warnHandler = () => {};
    app.provide('chefsService', chefsService);
    app.provide('reportService', {});
    app.provide('courtLocationService', courtLocationService);
    app.mount(host);
  }

  async function getFakeFilingElement(
    formKey?: string
  ): Promise<FakeChefsFormViewer> {
    for (let i = 0; i < 50; i++) {
      const selector = formKey ? `[form-id="formid-${formKey}"]` : '';
      const el = host.querySelector(`chefs-form-viewer${selector}`);
      if (el) return el as FakeChefsFormViewer;
      await nextTick();
      await Promise.resolve();
    }
    throw new Error('chefs-form-viewer element was never created');
  }

  it.each(['unvisited', 'already visited'] as const)(
    'clears a removed applicant when Step 4 is %s',
    async (visit) => {
      const runtime = useRuntimeConfigStore(pinia);
      const state = useWizardStateStore(pinia);
      const data = useWizardDataStore(pinia);
      runtime.wizardOrchestrationMode = 'active';
      vi.spyOn(console, 'debug').mockImplementation(() => {});
      const related = 'form-related-people';
      const applicant = 'form-applicant';
      const applicantInfo = 'form-applicant-information';
      const upsertStepData = vi
        .fn<
          (
            submissionId: string,
            stepKey: string,
            payload: { data: string }
          ) => Promise<void>
        >()
        .mockResolvedValue(undefined);
      const chefsService = {
        ...makeChefsService(async () => [
          {
            formId: related,
            data: JSON.stringify({
              spouse: {
                spouseExists: 'yes',
                spouseData: [
                  {
                    spouseName: 'Selected Person',
                    spouseIsAlive: 'yes',
                    spouseIsAdult: 'yes',
                    spouseIsCompetent: 'yes',
                  },
                ],
              },
            }),
          },
          {
            formId: applicant,
            data: JSON.stringify({
              applicant: {
                applicantNameSelection: 'Selected Person',
                applicantName: 'Selected Person',
              },
            }),
          },
        ]),
        upsertStepData,
      };
      try {
        state.setSteps([
          {
            key: related,
            number: 3,
            title: 'Related people',
            defaultSubstep: 'form-spouse',
            substeps: [{ key: 'form-spouse', label: 'Spouse' }],
          },
          {
            key: applicant,
            number: 4,
            title: 'Applicant',
            defaultSubstep: applicantInfo,
            substeps: [
              { key: applicantInfo, label: 'Information About Applicant' },
            ],
          },
        ]);
        state.setStepStatus(applicantInfo, 'completed');
        const activeStep = ref(
          visit === 'already visited' ? applicant : related
        );
        const viewer = ref<InstanceType<typeof StepFormViewer> | null>(null);
        app = createApp({
          render: () =>
            h(StepFormViewer, {
              ref: viewer,
              activeStep: activeStep.value,
              stepKeys: ['survey', related, applicant],
              substepToStepMap: {
                [applicantInfo]: applicant,
                'form-spouse': related,
              },
              surveyStepKey: 'survey',
              submissionPublicId: 'sub-123',
              onHydrationComplete: data.startGate,
            }),
        });
        app.use(pinia);
        app.config.warnHandler = () => {};
        app.provide('chefsService', chefsService);
        app.provide('reportService', {});
        app.provide('courtLocationService', undefined);
        app.mount(host);
        let applicantForm: FakeFormioInstance | undefined;
        let calculateApplicantName: ReturnType<typeof vi.fn> | undefined;
        if (visit === 'already visited') {
          const applicantEl = await getFakeFilingElement(applicant);
          applicantForm = applicantEl.formioInstance;
          const fields = (applicantForm.data.applicant = {
            applicantNameSelection: '',
            applicantName: '',
          });
          calculateApplicantName = vi.fn(() => {
            fields.applicantName = fields.applicantNameSelection;
          });
          applicantForm.on('change', calculateApplicantName);
          applicantEl.dispatchEvent(new CustomEvent('formio:ready'));
          expect(fields.applicantName).toBe('Selected Person');
          activeStep.value = related;
        }
        const el = await getFakeFilingElement(related);
        el.formioInstance.data.spouse = {};
        el.dispatchEvent(new CustomEvent('formio:ready'));
        await nextTick();
        await Promise.resolve();
        expect(data.accumulatedData.applicantName).toBe('Selected Person');

        el.formioInstance.data.spouse = { spouseExists: 'no', spouseData: [] };
        el.dispatchEvent(new CustomEvent('formio:change'));
        expect(data.accumulatedData.applicantName).toBe('');
        expect(state.statusMap[applicantInfo]).toBe('incomplete');
        await viewer.value!.flushAllSteps();

        const payload = upsertStepData.mock.calls.find(
          ([, key]) => key === applicant
        )?.[2];
        expect(payload && JSON.parse(payload.data)).toMatchObject({
          applicant: {
            applicantNameSelection: '',
            applicantName: '',
          },
        });
        const surveyPayload = upsertStepData.mock.calls.find(
          ([, key]) => key === 'survey'
        )?.[2];
        expect(
          surveyPayload &&
            JSON.parse(JSON.parse(surveyPayload.data).hostWizardState)
        ).toMatchObject({
          statusMap: { [applicantInfo]: 'incomplete' },
        });
        if (applicantForm) {
          calculateApplicantName?.mockClear();
          activeStep.value = applicant;
          await nextTick();
          expect(calculateApplicantName).toHaveBeenCalled();
          expect(applicantForm.data.applicant).toMatchObject({
            applicantNameSelection: '',
            applicantName: '',
          });
          expect(window.wizardValidateStep?.(applicantInfo)).toBe(false);
          // Validate a fresh choice before Form.io emits its change event.
          applicantForm.data.applicant.applicantNameSelection = '__other__';
          applicantForm.data.applicant.applicantOtherName = 'New Applicant';
          expect(window.wizardValidateStep?.(applicantInfo)).toBe(true);
          expect(data.accumulatedData.applicantName).toBe('New Applicant');
        } else {
          expect(chefsService.getAuthToken).not.toHaveBeenCalledWith(applicant);
        }
      } finally {
        app?.unmount();
        app = null;
        data.reset();
        state.reset();
        runtime.wizardOrchestrationMode = 'off';
      }
    }
  );

  it('hydrates existing container objects before child calculations run', async () => {
    mountViewer(
      makeChefsService(async () => [
        {
          formId: 'form-applicant',
          data: JSON.stringify({
            applicant: {
              applicantOrgTitle: 'Director',
              applicantOrgAddressCity: 'Seattle',
              applicantOrgAddressCountry: 'United States',
            },
          }),
        },
      ])
    );
    const el = await getFakeFilingElement();
    const applicant = {
      applicantOrgTitle: '',
      applicantOrgAddressCity: '',
      applicantOrgAddressCountry: 'Canada',
    };
    el.formioInstance.data.applicant = applicant;
    el.formioInstance.components.applicantOrgAddressCity = { data: applicant };
    el.dispatchEvent(new CustomEvent('formio:ready'));
    await nextTick();

    // A child's calculateValue reads its retained data object, not just root data.
    const childData = el.formioInstance.getComponent(
      'applicantOrgAddressCity'
    ).data;
    const calculatedCity = childData.applicantOrgTitle
      ? childData.applicantOrgAddressCity
      : '';
    expect(calculatedCity).toBe('Seattle');
    expect(childData.applicantOrgAddressCountry).toBe('United States');
    expect(childData).toBe(el.formioInstance.data.applicant);
  });

  it('injects a courthouse name loaded from another step on the very first render (no revisit needed)', async () => {
    // Resume flow: the DB already has form-applicant's data by the time
    // getAllStepData resolves — this is the exact scenario reported: land
    // straight on form-filing (step 8) and see the courthouse name without
    // navigating away and back.
    const chefsService = makeChefsService(async () => [
      {
        formId: 'form-applicant',
        data: JSON.stringify({
          applicant: {
            applicantCourthouse: 6011,
            applicantCourthouseName: 'Vancouver Law Courts',
          },
        }),
        updatedAt: '2026-01-01T00:00:00Z',
        createdAt: '2026-01-01T00:00:00Z',
      },
    ]);

    const onHydrationComplete = vi.fn(() => {
      expect(chefsService.getAuthToken).not.toHaveBeenCalled();
    });
    mountViewer(chefsService, onHydrationComplete);

    const el = await getFakeFilingElement();
    expect(onHydrationComplete).toHaveBeenCalledOnce();
    expect(el.formioInstance.data).toEqual({});

    // form.io fires formio:ready before its component tree has built the
    // default data object on a cached load — data is still empty here.
    el.dispatchEvent(new CustomEvent('formio:ready'));

    // form.io then populates its own default fields and fires a change
    // event once the data object exists.
    el.formioInstance.data.someFilingOwnField = '';
    el.formioInstance.emit('change', { data: el.formioInstance.data });
    await nextTick();

    expect(el.formioInstance.data.applicantCourthouseName).toBe(
      'Vancouver Law Courts'
    );
    expect(el.formioInstance.data.applicantCourthouse).toBe(6011);
  });

  it('injects data that only lands in the store between formio:ready and the deferred change event', async () => {
    // Regression guard for the stale-snapshot bug: injectData() must read
    // wizardDataStore.accumulatedData fresh at change-time, not capture it
    // before waiting for the deferred change event.
    const chefsService = makeChefsService(async () => []);

    mountViewer(chefsService);

    const el = await getFakeFilingElement();
    el.dispatchEvent(new CustomEvent('formio:ready'));
    await nextTick();

    // Simulate data arriving (e.g. a slower parallel hydration source)
    // after formio:ready fired but before form.io's default-data change
    // event — the window the old, stale-captured `accumulated` snapshot
    // would have missed.
    const wizardDataStore = useWizardDataStore();
    wizardDataStore.setStepData('form-applicant', {
      applicant: {
        applicantCourthouse: 6011,
        applicantCourthouseName: 'Vancouver Law Courts',
      },
    });

    el.formioInstance.data.someFilingOwnField = '';
    el.formioInstance.emit('change', { data: el.formioInstance.data });
    await nextTick();

    expect(el.formioInstance.data.applicantCourthouseName).toBe(
      'Vancouver Law Courts'
    );
  });

  it('injects data even when the form never fires a change event (e.g. a static step with no input components)', async () => {
    // Regression guard: schemas with no input components (e.g. the
    // instructional-only Filing Instructions step) never fire a 'change'
    // event at all, since form.io has no default field values to set.
    // injectData() must not wait for 'change' forever in that case.
    vi.useFakeTimers();
    try {
      const chefsService = makeChefsService(async () => [
        {
          formId: 'form-applicant',
          data: JSON.stringify({
            applicant: {
              applicantCourthouse: 6011,
              applicantCourthouseName: 'Vancouver Law Courts',
            },
          }),
          updatedAt: '2026-01-01T00:00:00Z',
          createdAt: '2026-01-01T00:00:00Z',
        },
      ]);

      mountViewer(chefsService);

      const el = await getFakeFilingElement();
      el.dispatchEvent(new CustomEvent('formio:ready'));
      expect(el.formioInstance.data).toEqual({});

      // No 'change' event ever fires — only the bounded fallback timer
      // should trigger injection.
      await vi.advanceTimersByTimeAsync(600);

      expect(el.formioInstance.data.applicantCourthouseName).toBe(
        'Vancouver Law Courts'
      );
    } finally {
      vi.useRealTimers();
    }
  });

  it('loads courthouse options after form hydration and restores the saved selection', async () => {
    const getCourtLocations = vi.fn(async () => ({
      courts: [
        {
          name: 'Vancouver Law Courts',
          identifierCode: '6011',
          isSupremeCourt: true,
        },
      ],
    }));
    const service = { getCourtLocations };
    const chefsService = makeChefsService(async () => []);
    app = createApp(StepFormViewer, {
      activeStep: 'form-applicant',
      stepKeys: ['form-applicant'],
    });
    app.config.warnHandler = () => {};
    app.provide('chefsService', chefsService);
    app.provide('reportService', {});
    app.provide('courtLocationService', service);
    app.mount(host);

    const el = await getFakeFilingElement();
    const courthouse = {
      component: {
        data: { values: [] as Array<{ label: string; value: string }> },
      },
      dataValue: '',
      redraw: vi.fn(),
      setValue: vi.fn(function (this: { dataValue: unknown }, value: unknown) {
        this.dataValue = value;
      }),
      on: vi.fn(),
    };
    const nameField = { setValue: vi.fn() };
    el.formioInstance.components.applicantCourthouse = courthouse;
    el.formioInstance.components.applicantCourthouseName = nameField;
    el.formioInstance.data.applicant = { applicantCourthouse: 6011 };

    el.dispatchEvent(new CustomEvent('formio:ready'));
    await nextTick();
    await Promise.resolve();

    expect(getCourtLocations).toHaveBeenCalledOnce();
    expect(courthouse.component.data.values).toEqual([
      { label: 'Vancouver Law Courts', value: '6011' },
    ]);
    expect(courthouse.setValue).toHaveBeenCalledWith(6011, {
      modified: false,
    });
    expect(nameField.setValue).toHaveBeenCalledWith('Vancouver Law Courts', {
      modified: true,
    });
  });

  it('shows a retry after a location fetch fails and succeeds on retry', async () => {
    const getCourtLocations = vi
      .fn()
      .mockRejectedValueOnce(new Error('Unavailable'))
      .mockResolvedValueOnce({
        courts: [
          {
            name: 'Vancouver Law Courts',
            identifierCode: '6011',
            isSupremeCourt: true,
          },
        ],
      });
    const service = { getCourtLocations };
    const chefsService = makeChefsService(async () => []);
    app = createApp(StepFormViewer, {
      activeStep: 'form-applicant',
      stepKeys: ['form-applicant'],
    });
    app.config.warnHandler = () => {};
    app.provide('chefsService', chefsService);
    app.provide('reportService', {});
    app.provide('courtLocationService', service);
    app.mount(host);
    vi.spyOn(console, 'error').mockImplementation(() => {});

    const el = await getFakeFilingElement();
    const courthouse = {
      component: {
        data: { values: [] as Array<{ label: string; value: string }> },
      },
      dataValue: '',
      redraw: vi.fn(),
      setValue: vi.fn(),
      on: vi.fn(),
    };
    el.formioInstance.components.applicantCourthouse = courthouse;
    el.formioInstance.components.applicantCourthouseName = {
      setValue: vi.fn(),
    };
    el.dispatchEvent(new CustomEvent('formio:ready'));
    el.formioInstance.data.applicant = {};
    el.formioInstance.emit('change', { data: el.formioInstance.data });

    await vi.waitFor(() => expect(host.textContent).toContain('Retry'));

    const retryButton = [...host.querySelectorAll('button')].find(
      (button) => button.textContent?.trim() === 'Retry'
    );
    expect(retryButton).toBeDefined();
    retryButton!.click();

    for (let i = 0; i < 10 && getCourtLocations.mock.calls.length < 2; i++) {
      await nextTick();
      await Promise.resolve();
    }
    await nextTick();

    expect(getCourtLocations).toHaveBeenCalledTimes(2);
    expect(courthouse.component.data.values).toEqual([
      { label: 'Vancouver Law Courts', value: '6011' },
    ]);
    expect(host.textContent).not.toContain(
      'Courthouse locations could not be loaded.'
    );
  });

  it("drops a stale flat copy of another step's container field instead of re-saving it", async () => {
    // Polluted persisted state: the documents step previously claimed the
    // flattened assets field realPropertyEntries as its own.
    const chefsService = makeChefsService(async () => [
      {
        formId: 'form-assets',
        data: JSON.stringify({
          realProperty: { realPropertyEntries: [{ marketValue: 1234567 }] },
        }),
        updatedAt: '2026-01-01T00:00:00Z',
        createdAt: '2026-01-01T00:00:00Z',
      },
      {
        formId: 'form-application-documents',
        data: JSON.stringify({
          docsOwnField: 'keep',
          realPropertyEntries: [{ marketValue: 2000000 }],
        }),
        updatedAt: '2026-01-01T00:00:00Z',
        createdAt: '2026-01-01T00:00:00Z',
      },
    ]);

    app = createApp(StepFormViewer, {
      activeStep: 'form-application-documents',
      stepKeys: ['survey', 'form-assets', 'form-application-documents'],
      surveyStepKey: 'survey',
      submissionPublicId: 'sub-123',
    });
    app.config.warnHandler = () => {};
    app.provide('chefsService', chefsService);
    app.provide('reportService', {});
    app.provide('courtLocationService', undefined);
    const vm = app.mount(host) as unknown as {
      flushAllSteps: () => Promise<void>;
    };
    vi.spyOn(console, 'warn').mockImplementation(() => {});

    const el = await getFakeFilingElement();
    el.dispatchEvent(new CustomEvent('formio:ready'));
    el.formioInstance.data.docsOwnField = '';
    el.formioInstance.emit('change', { data: el.formioInstance.data });
    await nextTick();

    // The assets container value is injected, not the stale copy.
    expect(el.formioInstance.data.realPropertyEntries).toEqual([
      { marketValue: 1234567 },
    ]);

    // Form.io later surfaces a key another step holds as a container child.
    el.formioInstance.data.realPropertyExists = true;
    useWizardDataStore().setStepData('form-assets', {
      realProperty: {
        realPropertyEntries: [{ marketValue: 1234567 }],
        realPropertyExists: true,
      },
    });
    el.formioInstance.data.docsDynamicField = 'mine';

    await vm.flushAllSteps().catch(() => {});

    const docs = useWizardDataStore().getStepData('form-application-documents');
    expect(docs).not.toHaveProperty('realPropertyEntries');
    expect(docs).not.toHaveProperty('realPropertyExists');
    expect(docs.docsOwnField).toBe('keep');
    expect(docs.docsDynamicField).toBe('mine');
  });

  it("sends a step's live container value, not its stale flat alias, to the PDF", async () => {
    const chefsService = makeChefsService(async () => [
      {
        formId: 'form-assets',
        data: JSON.stringify({
          realProperty: { realPropertyEntries: [{ marketValue: 2000000 }] },
        }),
        updatedAt: '2026-01-01T00:00:00Z',
        createdAt: '2026-01-01T00:00:00Z',
      },
    ]);
    const generateReport = vi.fn(async () => ({ url: 'blob:fake' }));

    app = createApp(StepFormViewer, {
      activeStep: 'form-assets',
      stepKeys: ['survey', 'form-assets'],
      surveyStepKey: 'survey',
      submissionPublicId: 'sub-123',
    });
    app.config.warnHandler = () => {};
    app.provide('chefsService', chefsService);
    app.provide('reportService', { generateReport });
    app.provide('courtLocationService', undefined);
    const vm = app.mount(host) as unknown as {
      flushAllSteps: () => Promise<void>;
    };

    const el = await getFakeFilingElement();
    (el.formioInstance as any).component = {
      components: [
        {
          type: 'container',
          key: 'realProperty',
          components: [{ key: 'realPropertyEntries' }],
        },
      ],
    };
    el.dispatchEvent(new CustomEvent('formio:ready'));
    el.formioInstance.data.realProperty = { realPropertyEntries: [] };
    el.formioInstance.emit('change', { data: el.formioInstance.data });
    await nextTick();

    // Injection flattened the step's own container child back to the top.
    expect(el.formioInstance.data.realPropertyEntries).toEqual([
      { marketValue: 2000000 },
    ]);

    // The user edits the real (nested) field; the flat alias goes stale.
    el.formioInstance.data.realProperty = {
      realPropertyEntries: [{ marketValue: 2500000 }],
    };
    await vm.flushAllSteps().catch(() => {});

    await (window as any).probate.previewPdf(
      el.formioInstance,
      el.formioInstance.data,
      'x',
      'x',
      'P10',
      'probe'
    );

    const sent = (generateReport.mock.calls[0] as any)[0].submissionData;
    expect(sent.realPropertyEntries).toEqual([{ marketValue: 2500000 }]);
    expect(sent.realProperty.realPropertyEntries).toEqual([
      { marketValue: 2500000 },
    ]);
  });
});
