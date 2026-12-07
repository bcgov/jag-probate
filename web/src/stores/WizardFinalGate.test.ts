import { computeGateDecision } from '@/config/wizardOrchestrationGate';
import type { WizardStep } from '@/types/applicationStep';
import { createPinia, setActivePinia } from 'pinia';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { useRuntimeConfigStore } from './RuntimeConfigStore';
import { useWizardDataStore } from './WizardDataStore';
import { useWizardStateStore } from './WizardStateStore';

const deceased = 'form-deceased';
const will = 'form-testamentary-docs';
const related = 'form-related-people';
const applicant = 'form-applicant';
const applicantInfo = 'form-applicant-information';
const notify = 'form-notify';
const assets = 'form-assets';
const docs = 'form-application-documents';

const steps: WizardStep[] = [
  [deceased, deceased],
  [will, 'form-wills-notice', will],
  [
    related,
    'form-spouse',
    'form-children',
    'form-parent',
    'form-sibling',
    'form-creditors',
  ],
  [applicant, applicantInfo, 'form-citor', 'form-applicant-service'],
  [
    notify,
    'form-full-review',
    'form-tell-people',
    'form-preview-p1',
    'form-preview-pgt',
    'form-notify-people',
  ],
  [assets, 'form-assets-details'],
  [
    docs,
    'form-preview-p9',
    'form-preview-p5',
    'form-preview-p18',
    'form-preview-p10',
    'form-preview-p11',
    'form-preview-p2',
  ],
  ['form-filing', 'form-filing-instructions'],
].map(([key, ...substeps], number) => ({
  key,
  number,
  title: key,
  defaultSubstep: substeps[0],
  substeps: substeps.map((substep) => ({ key: substep, label: substep })),
}));

const willAnswers = {
  HaveYouLookedForDeceasedWillWellYN: 'yes',
  willExists: 'no',
  willsNoticeResultsReceived: 'yes',
};
const spouse = {
  spouseName: 'Selected Person',
  spouseIsAlive: 'yes',
  spouseIsAdult: 'yes',
  spouseIsCompetent: 'yes',
};
const applicantAnswers = {
  applicant: {
    applicantName: spouse.spouseName,
    applicantNameSelection: spouse.spouseName,
  },
};

function seed() {
  const state = useWizardStateStore();
  const data = useWizardDataStore();
  state.setSteps(steps);
  state.init(
    'form-spouse',
    { hiddenSteps: { [docs]: true }, hiddenSubsteps: {} },
    {
      [applicantInfo]: 'completed',
      'form-full-review': 'completed',
    },
    {}
  );
  data.setStepData(deceased, { showStep1Items: true });
  data.setStepData(will, willAnswers);
  data.setStepData(related, {
    spouse: { spouseExists: 'yes', spouseData: [spouse] },
  });
  data.setStepData(applicant, applicantAnswers);
  data.setStepData(assets, { q42CanIdentifyAssets: 'no' });
  data.startGate();
  return { state, data };
}

describe('wizard Final Gate', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    vi.spyOn(console, 'debug').mockImplementation(() => {});
  });
  afterEach(() => vi.restoreAllMocks());

  it('logs a redacted shadow comparison without changing navigation or payloads', () => {
    useRuntimeConfigStore().wizardOrchestrationMode = 'shadow';
    const { state, data } = seed();
    data.setStepData(related, {
      spouse: { spouseExists: 'no', spouseData: [] },
    });

    expect(state.isStepHidden(docs)).toBe(true);
    expect(state.statusMap[applicantInfo]).toBe('completed');
    expect(data.getPersistedSteps()[applicant]).toEqual(applicantAnswers);
    expect(console.debug).toHaveBeenLastCalledWith(
      '[wizard.finalGate.decision]',
      expect.objectContaining({
        activeSource: 'legacy',
        completionDiff: [applicantInfo],
        derivedDiff: [
          expect.objectContaining({
            key: 'applicantName',
            severity: 'critical',
          }),
        ],
      })
    );
    expect(JSON.stringify(vi.mocked(console.debug).mock.calls)).not.toContain(
      spouse.spouseName
    );
  });

  it('clears a removed applicant on both payload paths and ignores stale writes', () => {
    useRuntimeConfigStore().wizardOrchestrationMode = 'active';
    const { state, data } = seed();
    expect(state.isStepHidden(docs)).toBe(false);
    expect(state.statusMap[applicantInfo]).toBe('completed');
    expect(data.accumulatedData.applicantName).toBe(spouse.spouseName);

    data.setStepData(related, {
      spouse: { spouseExists: 'no', spouseData: [] },
      child: { childExists: 'no' },
    });
    expect(state.statusMap[applicantInfo]).toBe('incomplete');
    state.setStepStatus(applicantInfo, 'completed');
    expect(state.statusMap[applicantInfo]).toBe('incomplete');
    state.setAllStatuses({
      [applicantInfo]: 'completed',
      'form-spouse': 'completed',
    });
    expect(state.statusMap[applicantInfo]).toBe('incomplete');
    expect(state.statusMap['form-spouse']).toBe('completed');
    state.setSubstepVisibilityOverride('form-parent', false);
    data.setStepData(applicant, applicantAnswers); // A late Form.io calculation.

    expect(state.isSubstepHidden('form-parent')).toBe(false);
    expect(state.isNavigable(applicantInfo)).toBe(true);
    expect(state.isNavigable('form-applicant-service')).toBe(false);
    expect(data.accumulatedData).toMatchObject({
      applicantName: '',
      applicantNameSelection: '',
      applicant: { applicantName: '', applicantNameSelection: '' },
    });
    const clearedApplicant = { applicantName: '', applicantNameSelection: '' };
    expect(data.getStepData(applicant).applicant).toEqual(clearedApplicant);
    expect(data.getPersistedSteps()[applicant].applicant).toEqual(
      clearedApplicant
    );

    data.setStepData(related, {
      spouse: { spouseExists: 'yes', spouseData: [spouse] },
    });
    expect(data.getStepData(applicant).applicant).toEqual(clearedApplicant);
    expect(state.isNavigable('form-applicant-service')).toBe(false);

    data.setStepData(applicant, applicantAnswers);
    expect(state.isNavigable('form-applicant-service')).toBe(true);
    expect(state.statusMap[applicantInfo]).toBe('incomplete');
    state.setStepStatus(applicantInfo, 'completed');
    expect(state.statusMap[applicantInfo]).toBe('completed');
  });

  it('does not let one pathway unban remove a different blocker', () => {
    useRuntimeConfigStore().wizardOrchestrationMode = 'active';
    const { state, data } = seed();
    data.setStepData(will, {
      ...willAnswers,
      willsNoticeResultsReceived: 'no',
    });
    data.setStepData(related, {
      spouse: {
        spouseExists: 'yes',
        spouseData: [spouse],
        spouseCompleted2: 'no',
      },
    });
    expect(state.isNavigable('form-preview-p5')).toBe(false);
    data.setStepData(related, {
      spouse: {
        spouseExists: 'yes',
        spouseData: [spouse],
        spouseCompleted2: 'yes',
      },
    });
    state.banPathwayAfter('form-spouse', false);
    expect(state.isNavigable('form-preview-p5')).toBe(true);
    expect(state.isNavigable('form-filing-instructions')).toBe(false);
    data.setStepData(will, willAnswers);
    expect(state.isNavigable('form-filing-instructions')).toBe(true);
  });

  it('atomically accepts the latest cycle and rejects results from an old session', () => {
    useRuntimeConfigStore().wizardOrchestrationMode = 'active';
    const state = useWizardStateStore();
    const older = computeGateDecision(
      {
        data: willAnswers,
        snapshots: { [applicant]: applicantAnswers },
        steps,
        status: {},
      },
      { cycleId: state.nextGateCycle(), mode: 'active', trigger: 'navigation' }
    );
    const newer = computeGateDecision(
      {
        data: {},
        snapshots: {
          [applicant]: {
            applicant: {
              applicantNameSelection: '__other__',
              applicantOtherName: '  Other  ',
            },
          },
        },
        steps,
        status: {},
      },
      { cycleId: state.nextGateCycle(), mode: 'active', trigger: 'navigation' }
    );

    state.applyGateDecision(newer, '');
    state.applyGateDecision(older, '');
    expect(state.isStepHidden(related)).toBe(true);
    expect(state.applicantName).toBe('Other');
    state.reset();
    state.applyGateDecision(newer, '');
    expect(state.applicantName).toBeUndefined();
  });
});
