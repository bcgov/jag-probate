import { getOrderedSubstepKeys } from '@/config/wizardSteps';
import type { StepStatus, WizardStep } from '@/types/applicationStep';
import {
  buildNotifyPeopleRows,
  isNotifyRowComplete,
  summarizeNotifyRecipients,
} from '@/utils/notifyRecipients';
import {
  collectAllRelatedPeople,
  describeRepresentative,
} from '@/utils/relatedPeople';

export type GateMode = 'off' | 'shadow' | 'active';
export type GateTrigger =
  'canonical-data' | 'navigation' | 'hydration' | 'review';

type Data = Record<string, any>;
export const APPLICANT_STEP = 'form-applicant';
const APPLICANT_INFORMATION = 'form-applicant-information';
const RELATED_STEP = 'form-related-people';
const FAMILY_TYPES = ['spouse', 'child', 'grandchild', 'parent', 'sibling'];

export interface GateTopology {
  hiddenSteps: Record<string, boolean>;
  hiddenSubsteps: Record<string, boolean>;
  disabled: Record<string, boolean>;
  bansAfter: string[];
}

export interface GateDecision {
  topologyPatch: GateTopology;
  derivedDataPatch: ApplicantProjection;
  completionBlocked: string[];
  cycleId: number;
  trigger: GateTrigger;
  latencyMs: number;
  mode: Exclude<GateMode, 'off'>;
}

export interface ApplicantProjection {
  applicantName?: string;
  applicantNameSelection?: string;
}

interface GateInput {
  data: Data;
  steps: WizardStep[];
  snapshots: Record<string, Data>;
  status: Record<string, StepStatus>;
}

function namedRows(rows: unknown, key: string): Data[] {
  return Array.isArray(rows)
    ? rows.filter((row) => typeof row?.[key] === 'string' && row[key].trim())
    : [];
}

function familyVisibility(data: Data) {
  const spouses = namedRows(data.spouse?.spouseData, 'spouseName');
  const children = namedRows(data.child?.childData, 'childName');
  const parents = namedRows(data.parent?.parentData, 'parentName');
  const grandchildren = (child: Data) =>
    namedRows(child.gchildData, 'grandchildName');
  const needsGrandchildren = (child: Data) =>
    child.childIsAlive === 'no' && child.childGchildExists === 'yes';
  const answered = (answer: unknown, rows: Data[]) =>
    answer === 'no' || (answer === 'yes' && rows.length > 0);

  const spouseAnswer = data.spouse?.spouseExists;
  const childAnswer = data.child?.childExists;
  const showParents =
    answered(spouseAnswer, spouses) &&
    answered(childAnswer, children) &&
    (childAnswer !== 'yes' ||
      children.every(
        (child) => !needsGrandchildren(child) || grandchildren(child).length > 0
      )) &&
    !(
      spouseAnswer === 'yes' &&
      spouses.some((row) => row.spouseIsAlive === 'yes')
    ) &&
    !(
      childAnswer === 'yes' &&
      children.some(
        (row) =>
          row.childIsAlive === 'yes' ||
          (needsGrandchildren(row) &&
            grandchildren(row).some(
              (grandchild) => grandchild.grandchildIsAlive === 'yes'
            ))
      )
    );
  return {
    showParents,
    showSiblings:
      showParents &&
      answered(data.parent?.parentExists, parents) &&
      !parents.some((row) => row.parentIsAlive === 'yes'),
  };
}

/** The testamentary controller stops on explicit disqualifying answers. */
function allowsIntestatePath(d: Data): boolean {
  if (d.HaveYouLookedForDeceasedWillWellYN !== 'yes' || d.willExists !== 'no')
    return false;
  if (d.willGrantExists === 'yes' && d.existedGrantConfirmLimitations === false)
    return false;
  if (d.willsNoticeResultsReceived !== 'yes') return true;

  if (d.willsNoticeHasResults === 'no') {
    return (
      d.willsNoticeFoundWillOrOtherTestDocs !== 'yes' ||
      (d.willsNoticeRecognizeFoundWillOrOtherTestDocs !== 'yes' &&
        !(
          d.willsNoticeRecognizeFoundWillOrOtherTestDocs === 'no' &&
          d.willsNoticeOtherDocReasonsFinished === 'no'
        ))
    );
  }
  if (d.willsNoticeHasResults !== 'yes') return true;
  if (d.willsNoticeFoundIndicatedWills === 'yes') {
    const hasOther = d.willsNoticeIndicatedWillsOtherDocExists;
    const recognize =
      hasOther === 'yes'
        ? d.willsNoticeIndicatedWillsOtherDocRecognize1
        : hasOther === 'no'
          ? d.willWantToRecognizedYN
          : undefined;
    return (
      recognize !== 'yes' &&
      !(
        recognize === 'no' &&
        d.willsNoticeIndicatedWillsOtherDocReasonsFinished === 'no'
      )
    );
  }
  if (
    d.willsNoticeFoundIndicatedWills === 'no' &&
    d.willsNoticeDidNotFindIndicatedWillsOtherDocExists === 'yes'
  ) {
    const recognize = d.willsNoticeDidNotFindIndicatedWillsOtherDocRecognize;
    return (
      recognize !== 'yes' &&
      !(
        recognize === 'no' &&
        d.willsNoticeDidNotFindIndicatedWillsOtherDocReasonsFinished === 'no'
      )
    );
  }
  return true;
}

type Person = ReturnType<typeof collectAllRelatedPeople>[number];

function inApplicantScope(person: Person) {
  if (person.type === 'citor') return false;
  if (person.type !== 'grandchild') return true;
  const parent = person.parent?.record;
  return parent?.status === 'deceased' && !parent.died5DaysAfter;
}

function applicantChoices(person: Person): string[] {
  if (
    person.status === 'deceased' &&
    person.type !== 'creditorPerson' &&
    !person.died5DaysAfter
  )
    return [];
  const rep = person.representative;
  if (!rep)
    return person.status === 'deceased' && person.type === 'creditorPerson'
      ? []
      : [person.name];
  const names = rep.name ? [describeRepresentative(rep, person.name)] : [];
  if (rep.role === 'nominee' && !rep.formal) names.push(person.name);
  return names;
}

function deriveApplicant(input: GateInput, people: Person[]) {
  const { snapshots, data } = input;
  const snapshot = snapshots[APPLICANT_STEP];
  const a = snapshot ? (snapshot.applicant ?? snapshot) : data.applicant;
  if (!a || typeof a !== 'object') {
    return {
      applicant: undefined,
      applicantName:
        typeof data.applicantName === 'string'
          ? data.applicantName.trim()
          : undefined,
    };
  }
  const selection = a.applicantNameSelection;
  const selected = String(selection ?? '').trim();
  let applicantName = selected;
  if (selected === '__other__') {
    applicantName = String(a.applicantOtherName ?? '').trim();
  } else if (selected && snapshots[RELATED_STEP]) {
    applicantName =
      people
        .flatMap(applicantChoices)
        .find(
          (name) =>
            name.trim() === selected ||
            name
              .trim()
              .replace(
                /[&<>"'{}]/g,
                (character) => '&#' + character.charCodeAt(0) + ';'
              ) === selected
        )
        ?.trim() ?? '';
  } else if (!('applicantNameSelection' in a)) {
    // Older submissions may only have the computed output.
    applicantName = String(a.applicantName ?? '').trim();
  }
  return {
    applicant: a,
    applicantName,
    applicantNameSelection:
      selected && !applicantName && selected !== '__other__'
        ? ''
        : typeof selection === 'string'
          ? selection
          : undefined,
  };
}

function applicantBan(
  a: Data | undefined,
  name: string | undefined,
  people: Person[],
  knownPeople: boolean
) {
  if (!a) return undefined;
  if (name === '') return APPLICANT_INFORMATION;
  const selected =
    a.applicantNameSelection === '__other__'
      ? []
      : people.filter((person) => person.name.trim() === name);
  const child = selected.some((p) => p.type === 'child');
  const grandchild = selected.some(
    (p) => p.type === 'grandchild' && p.status === 'adult-competent'
  );
  const hasSuccessor = (type: string) =>
    people.some((p) => p.type === type && (p.isAlive || p.died5DaysAfter));
  const spousePath = (child || grandchild) && hasSuccessor('spouse');
  const grandchildChildPath = grandchild && hasSuccessor('child');
  const creditor =
    !child &&
    people.find(
      (p) =>
        (p.type === 'creditorOrg' || p.type === 'creditorPerson') &&
        applicantChoices(p).some((choice) => choice.trim() === name)
    )?.type;
  const other = a.applicantNameSelection === '__other__';
  const family = people.filter((p) => FAMILY_TYPES.includes(p.type));
  const nominationType = spousePath
    ? 'spouse'
    : grandchildChildPath
      ? 'child'
      : '';
  const nominators = family.filter(
    (p) =>
      p.status === 'adult-competent' &&
      (!(child || grandchild) || p.type === nominationType)
  );
  const nominator = String(a.applicantNominator ?? '');
  const selectedKind = nominator.startsWith('spouse::')
    ? 'spouse'
    : nominator.startsWith('child::')
      ? 'child'
      : nominator
        ? 'intestate'
        : '';
  const kind =
    (child || grandchild) && selectedKind !== nominationType
      ? ''
      : selectedKind;
  const consent =
    kind === 'child'
      ? a.applicantChildConsent
      : kind === 'intestate'
        ? a.applicantIntestateConsent
        : undefined;
  const organization = creditor === 'creditorOrg';
  const needsAuthority = !child && !grandchild;
  const onNominationPath =
    other || creditor || spousePath || grandchildChildPath;
  const nominated = onNominationPath && a.applicantHasBeenNominated === 'yes';
  const courtPath =
    a.applicantHasBeenNominated === 'no' &&
    (creditor ||
      spousePath ||
      grandchildChildPath ||
      (other && a.applicantIsOtherSuccessor === 'no'));
  const orgNotAuthorized = a.applicantOrgAuthorized === 'no';

  if (
    (nominated &&
      (consent === 'no' ||
        (knownPeople
          ? nominators.length === 0
          : String(a.applicantNominatorOptionsSync) === '0') ||
        ((kind === 'spouse' || consent === 'yes') &&
          needsAuthority &&
          (creditor ? organization : a.applicantNomineeIsOrg === 'yes') &&
          orgNotAuthorized))) ||
    (other &&
      a.applicantHasBeenNominated === 'no' &&
      (knownPeople
        ? family.length > 0
        : a.applicantStep3PeopleExist === true) &&
      a.applicantCourtAppointed === 'no') ||
    (courtPath &&
      (a.applicantCourtAppointed === 'no' ||
        (a.applicantCourtAppointed === 'yes' &&
          needsAuthority &&
          (creditor ? organization : a.applicantCourtOrg === 'yes') &&
          orgNotAuthorized)))
  ) {
    return APPLICANT_INFORMATION;
  }
  return a.applicantHasLawyer === 'yes' ? 'form-applicant-service' : undefined;
}

const RELATED_BANS = [
  ['form-spouse', 'spouse', 'spouseCompleted2'],
  ['form-children', 'child', 'childCompleted2'],
  ['form-parent', 'parent', 'parentCompleted2'],
  ['form-sibling', 'sibling', 'siblingCompleted2'],
  ['form-creditors', 'creditor', 'creditorCompleted'],
] as const;

/** Targets for one cutoff, shared by the legacy store and Gate. */
export function pathwayTargets(steps: WizardStep[], cutoff: string): string[] {
  const ordered = getOrderedSubstepKeys(steps);
  const parents = new Map(
    steps.flatMap((step) =>
      step.substeps.map((substep) => [substep.key, step.key] as const)
    )
  );
  const parentOf = (key: string) => parents.get(key) ?? key;
  const index = ordered.includes(cutoff)
    ? ordered.indexOf(cutoff)
    : ordered.map(parentOf).lastIndexOf(cutoff);
  if (index < 0) return [];
  const later = ordered.slice(index + 1);
  const parent = parentOf(cutoff);
  return [
    ...new Set([
      ...later,
      ...later.map(parentOf).filter((key) => key !== parent),
    ]),
  ];
}

export function computeGateDecision(
  input: GateInput,
  metadata: Pick<GateDecision, 'cycleId' | 'trigger' | 'mode'>
): GateDecision {
  const start = performance.now();
  const { steps, snapshots } = input;
  const data = { ...input.data };
  const deceased = snapshots['form-deceased'] ?? data;
  const testamentary = snapshots['form-testamentary-docs'] ?? data;
  const assets = snapshots['form-assets'] ?? data;
  // A stale injected copy must not win over the step which owns an answer.
  if (snapshots[RELATED_STEP]) {
    for (const key of ['spouse', 'child', 'parent', 'sibling', 'creditor'])
      data[key] = snapshots[RELATED_STEP][key];
  }
  const people = collectAllRelatedPeople(data).filter(inApplicantScope);
  const { applicant, ...derivedDataPatch } = deriveApplicant(
    { ...input, data },
    people
  );
  const { applicantName } = derivedDataPatch;
  if (applicant)
    data.applicant = {
      ...applicant,
      ...definedApplicantFields(derivedDataPatch),
    };
  const rawDelivery =
    snapshots['form-notify']?.notifyPeople?.notifyPeopleData ??
    data.notifyPeople?.notifyPeopleData ??
    data.notifyPeopleData;
  const rows =
    applicant || snapshots[RELATED_STEP] || data.spouse || data.child
      ? buildNotifyPeopleRows(data, rawDelivery)
      : Array.isArray(rawDelivery)
        ? rawDelivery
        : [];

  const { hasRecipients, hasMinorOrIncapable } =
    summarizeNotifyRecipients(data);
  const { showParents, showSiblings } = familyVisibility(data);
  const allowed = allowsIntestatePath(testamentary);
  // CHEFS still validates the review's rendered required fields; completion
  // is a progression input, not a visibility write.
  const reviewed = allowed && input.status['form-full-review'] === 'completed';
  const assetsReady =
    assets.q42CanIdentifyAssets === 'yes' ||
    assets.q42CanIdentifyAssets === 'no';
  const assetsConfirmed = assets.q424AssetsConfirmed === 'yes';
  const country = String(deceased.deceasedAddressCountry ?? '')
    .trim()
    .toLowerCase();
  const province = String(deceased.deceasedAddressProvince ?? '')
    .trim()
    .toLowerCase();
  const bcAddress = country === 'canada' && province === 'british columbia';
  const outsideAssets =
    (!country || country === 'canada') &&
    (!province || province === 'british columbia');
  const searchReceived = testamentary.willsNoticeResultsReceived === 'yes';
  const docsReady = reviewed && assetsReady;
  const testamentaryVisible =
    deceased.showStep1Items === true ||
    input.status['form-deceased'] === 'completed' ||
    !!snapshots['form-testamentary-docs'];
  const visibleSteps: Record<string, boolean> = {
    'form-testamentary-docs': testamentaryVisible,
    [RELATED_STEP]: allowed,
    [APPLICANT_STEP]: allowed,
    'form-notify': allowed,
    'form-assets': reviewed,
    'form-application-documents': docsReady,
    'form-filing': docsReady,
  };
  const visibleSubsteps: Record<string, boolean> = {
    'form-testamentary-docs': testamentaryVisible,
    'form-spouse': allowed,
    'form-children': allowed,
    'form-parent': showParents,
    'form-sibling': showSiblings,
    'form-creditors': allowed,
    [APPLICANT_INFORMATION]: allowed,
    'form-citor':
      applicant?.applicantCited === 'yes' &&
      applicant.applicantCitorNewExists === 'yes',
    'form-applicant-service': allowed,
    'form-full-review': allowed,
    'form-tell-people': reviewed,
    'form-preview-p1': reviewed && hasRecipients,
    'form-preview-pgt': reviewed && hasMinorOrIncapable,
    'form-notify-people': reviewed && hasRecipients,
    'form-assets-details': reviewed,
    'form-assets-real-property-outside-bc': outsideAssets,
    'form-assets-tangible-personal-property-outside-bc': outsideAssets,
    'form-preview-p9': assetsReady && rows.length > 0,
    'form-preview-p5': assetsReady,
    'form-preview-p10': searchReceived && assetsConfirmed && bcAddress,
    'form-preview-p11': searchReceived && assetsConfirmed && !bcAddress,
    'form-preview-p18': searchReceived && assetsReady && !assetsConfirmed,
    'form-preview-p2': searchReceived,
    'form-filing-instructions': docsReady,
  };
  const stepKeys = steps.map(({ key }) => key);
  const substepKeys = getOrderedSubstepKeys(steps);
  const visible = (key: string) => visibleSubsteps[key] !== false;
  const relatedBan = RELATED_BANS.find(
    ([key, container, field]) =>
      allowed && visible(key) && data[container]?.[field] === 'no'
  )?.[0];
  const bansAfter = [
    relatedBan,
    allowed
      ? applicantBan(
          applicant,
          applicantName,
          people,
          !!snapshots[RELATED_STEP]
        )
      : undefined,
    rows.length && !rows.every(isNotifyRowComplete)
      ? 'form-notify-people'
      : undefined,
    docsReady && testamentary.willsNoticeResultsReceived === 'no'
      ? 'form-preview-p5'
      : undefined,
  ].filter(
    (key): key is string =>
      !!key && (substepKeys.includes(key) || stepKeys.includes(key))
  );

  // Independent blockers compose; removing one cannot clear another's lock.
  const blocked = new Set(
    bansAfter.flatMap((key) => pathwayTargets(steps, key))
  );
  const possibleCutoffs = [
    ...RELATED_BANS.map(([key]) => key),
    APPLICANT_INFORMATION,
    'form-applicant-service',
    'form-notify-people',
    'form-preview-p5',
  ];
  const ownedDisabled = new Set(
    possibleCutoffs.flatMap((key) => pathwayTargets(steps, key))
  );
  if (substepKeys.includes('form-assets-additional-information'))
    ownedDisabled.add('form-assets-additional-information');
  const hidden = (keys: string[], visibility: Record<string, boolean>) =>
    Object.fromEntries(
      keys
        .filter((key) => Object.prototype.hasOwnProperty.call(visibility, key))
        .map((key) => [key, !visibility[key]])
    );
  return {
    topologyPatch: {
      hiddenSteps: hidden(stepKeys, visibleSteps),
      hiddenSubsteps: hidden(substepKeys, visibleSubsteps),
      disabled: Object.fromEntries(
        [...ownedDisabled].map((key) => [key, blocked.has(key)])
      ),
      bansAfter,
    },
    derivedDataPatch,
    completionBlocked:
      applicantName === '' && substepKeys.includes(APPLICANT_INFORMATION)
        ? [APPLICANT_INFORMATION]
        : [],
    ...metadata,
    latencyMs: performance.now() - start,
  };
}

export function definedApplicantFields(projection: ApplicantProjection) {
  const { applicantName, applicantNameSelection } = projection;
  return {
    ...(applicantName !== undefined ? { applicantName } : {}),
    ...(applicantNameSelection !== undefined ? { applicantNameSelection } : {}),
  };
}

export function applyApplicantProjection(
  data: Data,
  projection?: ApplicantProjection
): Data {
  if (!projection) return data;
  const fields = definedApplicantFields(projection);
  return {
    ...data,
    ...fields,
    ...(data.applicant ? { applicant: { ...data.applicant, ...fields } } : {}),
  };
}
