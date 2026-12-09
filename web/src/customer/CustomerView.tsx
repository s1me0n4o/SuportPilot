import { useId, useState, type FormEvent } from 'react';
import { gatewayClient, type GatewayClient } from '../api/gatewayClient';
import { errorMessage } from '../api/messages';
import { KeyField } from '../components/KeyField';
import { TicketItem, type SubmittedTicket } from './TicketItem';
import { validateTicket, type TicketErrors, type TicketField } from './ticketValidation';

interface CustomerViewProps {
  apiKey: string | null;
  onKeyChange: (key: string | null) => void;
  client?: GatewayClient;
}

const FIELDS: TicketField[] = ['requesterId', 'subject', 'body'];

/**
 * Demo stand-in for a tenant's own integration: submit a ticket with a Tickets key and watch the AI answer arrive.
 * Submitted tickets are kept in memory for this page only, newest first.
 */
export function CustomerView({ apiKey, onKeyChange, client = gatewayClient }: CustomerViewProps) {
  const [requesterId, setRequesterId] = useState('');
  const [subject, setSubject] = useState('');
  const [body, setBody] = useState('');
  const [errors, setErrors] = useState<TicketErrors>({});
  const [formError, setFormError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);
  const [tickets, setTickets] = useState<SubmittedTicket[]>([]);
  const idPrefix = useId();

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (apiKey === null || submitting) {
      return;
    }

    const ticket = { requesterId, subject, body };
    const found = validateTicket(ticket);
    setErrors(found);
    setFormError(null);
    if (Object.keys(found).length > 0) {
      return;
    }

    setSubmitting(true);
    try {
      const result = await client.submitTicket(apiKey, ticket);
      if (result.ok) {
        setTickets((current) => [{ id: result.data.id, subject }, ...current]);
        setSubject('');
        setBody('');
      } else if (result.error.kind === 'validation') {
        const serverErrors: TicketErrors = {};
        for (const field of FIELDS) {
          const messages = result.error.errors[field];
          if (messages !== undefined) {
            serverErrors[field] = messages;
          }
        }

        setErrors(serverErrors);
        setFormError(errorMessage(result.error));
      } else {
        setFormError(errorMessage(result.error));
      }
    } finally {
      setSubmitting(false);
    }
  }

  const fieldId = (field: TicketField) => `${idPrefix}-${field}`;
  const fieldErrors = (field: TicketField) =>
    errors[field]?.map((message) => (
      <span key={message} className="field-error">
        {message}
      </span>
    ));

  return (
    <section className="view" aria-label="Customer view">
      <p className="demo-note">
        Demo only: this view stands in for a tenant&apos;s own integration. A real customer never holds a tenant API key.
      </p>
      <KeyField label="Tickets key" isSet={apiKey !== null} onChange={onKeyChange} />

      <form className="ticket-form" onSubmit={(event) => void submit(event)} noValidate>
        <h2>New ticket</h2>
        <label htmlFor={fieldId('requesterId')}>Requester id</label>
        <input
          id={fieldId('requesterId')}
          value={requesterId}
          onChange={(event) => setRequesterId(event.target.value)}
          aria-invalid={errors.requesterId !== undefined}
        />
        {fieldErrors('requesterId')}

        <label htmlFor={fieldId('subject')}>Subject</label>
        <input
          id={fieldId('subject')}
          value={subject}
          onChange={(event) => setSubject(event.target.value)}
          aria-invalid={errors.subject !== undefined}
        />
        {fieldErrors('subject')}

        <label htmlFor={fieldId('body')}>Message</label>
        <textarea
          id={fieldId('body')}
          rows={6}
          value={body}
          onChange={(event) => setBody(event.target.value)}
          aria-invalid={errors.body !== undefined}
        />
        {fieldErrors('body')}

        {formError !== null && (
          <p className="error" role="alert">
            {formError}
          </p>
        )}
        <button type="submit" disabled={apiKey === null || submitting}>
          Submit ticket
        </button>
        {apiKey === null && <p className="notice">Set the Tickets key to submit a ticket.</p>}
      </form>

      <h2>Your tickets</h2>
      {tickets.length === 0 ? (
        <p className="notice">No tickets submitted yet.</p>
      ) : (
        <ul className="tickets">
          {tickets.map((ticket) => (
            <TicketItem key={ticket.id} ticket={ticket} apiKey={apiKey} client={client} />
          ))}
        </ul>
      )}
    </section>
  );
}
