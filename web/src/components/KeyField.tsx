import { useId, useState, type FormEvent } from 'react';

interface KeyFieldProps {
  label: string;
  isSet: boolean;
  onChange: (key: string | null) => void;
}

/**
 * Takes an API key at runtime. The key goes to the parent's React state only; the field is cleared once the key is set
 * and the key is never shown again.
 */
export function KeyField({ label, isSet, onChange }: KeyFieldProps) {
  const [draft, setDraft] = useState('');
  const inputId = useId();

  function submitKey(event: FormEvent) {
    event.preventDefault();
    const key = draft.trim();
    if (key.length > 0) {
      setDraft('');
      onChange(key);
    }
  }

  if (isSet) {
    return (
      <div className="key-field">
        <span className="key-label">{label}</span>
        <span className="key-status">Key set</span>
        <button type="button" onClick={() => onChange(null)}>
          Forget key
        </button>
      </div>
    );
  }

  return (
    <form className="key-field" onSubmit={submitKey}>
      <label htmlFor={inputId}>{label}</label>
      <input
        id={inputId}
        type="password"
        autoComplete="off"
        spellCheck={false}
        value={draft}
        onChange={(event) => setDraft(event.target.value)}
      />
      <button type="submit" disabled={draft.trim().length === 0}>
        Use key
      </button>
    </form>
  );
}
