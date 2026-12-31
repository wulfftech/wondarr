import { Group, MultiSelect, Text } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { User, Users } from 'lucide-react';
import { useState } from 'react';
import { useDomainDirectory, type DomainMatch } from '../api/domainSignIn';

export type DirectoryEntry = Pick<DomainMatch, 'sid' | 'name' | 'kind'> & { fullName?: string | null };

/** Groups and users out of the domain's own directory; nothing else can be put in. */
export function DirectoryPicker({
  label,
  value,
  onChange,
  error,
  exclude = [],
  usersOnly = false,
  max,
}: {
  label: string;
  /** What shows as picked. A picker that adds to a list of its own keeps this empty. */
  value: DirectoryEntry[];
  onChange: (value: DirectoryEntry[]) => void;
  error?: string | undefined;
  /** Sids that are on the list already. */
  exclude?: string[];
  usersOnly?: boolean;
  max?: number;
}) {
  const [term, setTerm] = useState('');
  const [wanted, setOpened] = useState(false);
  // The field keeps the focus after a pick and would show the list again, with nothing more to take from it.
  const full = max !== undefined && value.length >= max;
  const opened = wanted && !full;
  const [debounced] = useDebouncedValue(term.trim(), 250);
  const directory = useDomainDirectory(debounced, opened);

  const found = (directory.data ?? []).filter((entry) => !exclude.includes(entry.sid));
  // What is picked stays known when the list no longer shows it.
  const entries = new Map<string, DirectoryEntry>([...value, ...found].map((entry) => [entry.sid, entry]));
  const ofKind = (kind: DirectoryEntry['kind']) =>
    [...entries.values()].filter((entry) => entry.kind === kind).map(({ sid, name }) => ({ value: sid, label: name }));
  const users = { group: 'Users', items: ofKind('user') };

  return (
    <MultiSelect
      label={label}
      searchable
      hidePickedOptions
      maxValues={max}
      data={usersOnly ? [users] : [{ group: 'Groups', items: ofKind('group') }, users]}
      value={value.map((entry) => entry.sid)}
      searchValue={term}
      error={error ?? directory.error?.message}
      loading={opened && directory.isFetching}
      maxDropdownHeight={320}
      dropdownOpened={opened}
      // The server has searched already, in more names than the one shown.
      filter={({ options }) => options}
      nothingFoundMessage={opened && directory.isSuccess && !directory.isFetching ? 'No matches' : undefined}
      renderOption={({ option }) => {
        const entry = entries.get(option.value);

        return (
          <Group gap="xs" wrap="nowrap">
            {entry?.kind === 'group' ? <Users size={16} aria-hidden /> : <User size={16} aria-hidden />}
            <Text size="sm">{option.label}</Text>
            {entry?.fullName != null && (
              <Text size="sm" c="dimmed" truncate>
                {entry.fullName}
              </Text>
            )}
          </Group>
        );
      }}
      onKeyDown={(event) => {
        // Enter takes the marked entry. With none marked it must not send the form with half a name typed.
        if (event.key === 'Enter' && term !== '') {
          event.preventDefault();
        }
      }}
      onSearchChange={(text) => setTerm(full ? '' : text)}
      onDropdownOpen={() => {
        // Not kept while full, or the list would come up by itself once the pick is taken away.
        setOpened(!full);
      }}
      onDropdownClose={() => {
        setOpened(false);
      }}
      onChange={(sids) => {
        if (max !== undefined && sids.length >= max) {
          setOpened(false);
        }

        onChange(sids.flatMap((sid) => entries.get(sid) ?? []));
      }}
    />
  );
}
