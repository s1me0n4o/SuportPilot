import { useEffect, useState } from 'react';
import { gatewayClient, type GatewayClient } from '../api/gatewayClient';
import { ERROR_MESSAGES } from '../api/messages';
import { UntrustedText } from '../components/UntrustedText';

export const POLL_INTERVAL_MS = 2000;
/** Longer than the Agent Worker's 3-minute handler timeout. */
export const POLL_DEADLINE_MS = 240000;

export interface SubmittedTicket {
  id: string;
  subject: string;
}

type PollState =
  | { kind: 'polling'; startedAt: number }
  | { kind: 'answered'; answer: string }
  | { kind: 'gaveUp' }
  | { kind: 'stopped'; message: string };

interface TicketItemProps {
  ticket: SubmittedTicket;
  apiKey: string | null;
  client?: GatewayClient;
}

/**
 * One submitted ticket. While it is Pending it polls getTicket every POLL_INTERVAL_MS with the current key, retrying
 * through outages, until it is Answered, a 401/403/404 stops it, or POLL_DEADLINE_MS passes. Unmounting stops it.
 */
export function TicketItem({ ticket, apiKey, client = gatewayClient }: TicketItemProps) {
  const [state, setState] = useState<PollState>(() => ({ kind: 'polling', startedAt: Date.now() }));
  const [lastStatus, setLastStatus] = useState('Pending');
  const [retryNote, setRetryNote] = useState<string | null>(null);

  useEffect(() => {
    if (state.kind !== 'polling' || apiKey === null) {
      return undefined;
    }

    const deadline = state.startedAt + POLL_DEADLINE_MS;
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout> | undefined;

    const schedule = () => {
      if (Date.now() + POLL_INTERVAL_MS > deadline) {
        setState({ kind: 'gaveUp' });
        return;
      }

      timer = setTimeout(() => void poll(), POLL_INTERVAL_MS);
    };

    const poll = async () => {
      const result = await client.getTicket(apiKey, ticket.id);
      if (cancelled) {
        return;
      }

      if (result.ok) {
        setRetryNote(null);
        setLastStatus(result.data.status);
        if (result.data.status === 'Answered') {
          setState({ kind: 'answered', answer: result.data.answer ?? '' });
          return;
        }
      } else {
        const { kind } = result.error;
        if (kind === 'unauthorized' || kind === 'forbidden' || kind === 'notFound') {
          setState({ kind: 'stopped', message: ERROR_MESSAGES[kind] });
          return;
        }

        // Outages, timeouts and the like are retried until the deadline.
        setRetryNote(`${ERROR_MESSAGES[kind]} Retrying.`);
      }

      schedule();
    };

    schedule();
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [state, apiKey, ticket.id, client]);

  return (
    <li className="ticket" data-ticket-id={ticket.id}>
      <div className="ticket-facts">
        <span className="ticket-id">Ticket {ticket.id}</span>
        <span className="ticket-subject">{ticket.subject}</span>
        <span className="ticket-status">Status: {state.kind === 'answered' ? 'Answered' : lastStatus}</span>
      </div>
      {state.kind === 'polling' && apiKey === null && (
        <p className="notice">Set the Tickets key to keep checking for the answer.</p>
      )}
      {state.kind === 'polling' && apiKey !== null && <p className="notice">Waiting for the answer…</p>}
      {state.kind === 'polling' && retryNote !== null && <p className="error">{retryNote}</p>}
      {state.kind === 'answered' && <UntrustedText label="AI answer (model-written)" text={state.answer} />}
      {state.kind === 'stopped' && (
        <p className="error" role="alert">
          Stopped checking: {state.message}
        </p>
      )}
      {state.kind === 'gaveUp' && (
        <p className="notice">
          Still waiting for an answer.{' '}
          <button type="button" onClick={() => setState({ kind: 'polling', startedAt: Date.now() })}>
            Check again
          </button>
        </p>
      )}
    </li>
  );
}
