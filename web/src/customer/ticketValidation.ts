// Client-side checks that mirror the Gateway's TicketValidator. A convenience only: the server checks again.
export const MAX_SUBJECT_LENGTH = 200;
export const MAX_BODY_LENGTH = 10000;
export const MAX_REQUESTER_ID_LENGTH = 100;
const REQUESTER_ID_PATTERN = /^[A-Za-z0-9._@:-]+$/;

export type TicketField = 'requesterId' | 'subject' | 'body';

export type TicketErrors = Partial<Record<TicketField, string[]>>;

function checkText(errors: TicketErrors, field: 'subject' | 'body', value: string, maxLength: number) {
  if (value.trim().length === 0) {
    errors[field] = [`The ${field} field is required.`];
  } else if (value.length > maxLength) {
    errors[field] = [`The ${field} field must be at most ${maxLength} characters.`];
  } else if (value.includes('\0')) {
    errors[field] = [`The ${field} field must not contain NUL characters.`];
  }
}

export function validateTicket(ticket: { requesterId: string; subject: string; body: string }): TicketErrors {
  const errors: TicketErrors = {};
  checkText(errors, 'subject', ticket.subject, MAX_SUBJECT_LENGTH);
  checkText(errors, 'body', ticket.body, MAX_BODY_LENGTH);

  if (ticket.requesterId.length === 0) {
    errors.requesterId = ['The requesterId field is required.'];
  } else if (ticket.requesterId.length > MAX_REQUESTER_ID_LENGTH) {
    errors.requesterId = [`The requesterId field must be at most ${MAX_REQUESTER_ID_LENGTH} characters.`];
  } else if (!REQUESTER_ID_PATTERN.test(ticket.requesterId)) {
    errors.requesterId = ['The requesterId field may contain only letters, digits and . _ @ : -'];
  }

  return errors;
}
