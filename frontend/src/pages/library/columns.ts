import { useState } from 'react';

/** Which of the Library table's columns are shown. Remembered per browser. */

const STORAGE_KEY = 'wondarr.library.columns';

/** Without these a row can't be selected, named or acted on, so they are always shown. */
const ALWAYS_SHOWN: ReadonlySet<string> = new Set(['Select', 'Title', 'Actions']);

const HIDDEN_BY_DEFAULT: ReadonlySet<string> = new Set(['Library']);

/** Only the columns the user changed, so a column added later starts at its own default. */
type ColumnChoices = Record<string, boolean>;

function readChoices(): ColumnChoices {
  try {
    const parsed: unknown = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? '{}');

    if (typeof parsed !== 'object' || parsed === null) {
      return {};
    }

    return Object.fromEntries(
      Object.entries(parsed).filter((entry): entry is [string, boolean] => typeof entry[1] === 'boolean'),
    );
  } catch {
    return {};
  }
}

export interface ColumnVisibility {
  canHide: (label: string) => boolean;
  isShown: (label: string) => boolean;
  setShown: (label: string, shown: boolean) => void;
}

export function useColumnVisibility(): ColumnVisibility {
  const [choices, setChoices] = useState(readChoices);
  const canHide = (label: string) => !ALWAYS_SHOWN.has(label);

  return {
    canHide,
    isShown: (label) => !canHide(label) || (choices[label] ?? !HIDDEN_BY_DEFAULT.has(label)),
    setShown: (label, shown) => {
      const next = { ...choices, [label]: shown };

      setChoices(next);

      try {
        localStorage.setItem(STORAGE_KEY, JSON.stringify(next));
      } catch {
        // Storage can be blocked; the choice then lasts until the page is left.
      }
    },
  };
}
