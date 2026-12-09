// The Gateway's response bodies, as the UI uses them, and small hand-written guards that check them at runtime.
// Only the fields the UI reads must be present and of the right type.

export interface SubmitTicketResponse {
  id: string;
  status: string;
}

export interface TicketResponse {
  id: string;
  status: string;
  answer: string | null;
}

export interface RefundRequest {
  id: string;
  ticketId: string;
  requesterId: string;
  orderId: string;
  paymentIds: string[];
  amount: number;
  approvedAmount: number | null;
  refundedAmount: number | null;
  reservedAmount: number;
  remainingAmount: number | null;
  currency: string;
  reason: string;
  status: string;
  kind: string;
  createdAt: string;
  decidedAt: string | null;
  decidedBy: string | null;
  approvedBy: string[];
  requiredApprovals: number;
}

export interface RefundRequestList {
  items: RefundRequest[];
}

export interface RefundTicket {
  ticketId: string;
  requesterId: string;
  subject: string;
  body: string;
  createdAt: string;
}

type Guard<T> = (value: unknown) => value is T;

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function isString(value: unknown): value is string {
  return typeof value === 'string';
}

function isNumber(value: unknown): value is number {
  return typeof value === 'number' && Number.isFinite(value);
}

function isStringArray(value: unknown): value is string[] {
  return Array.isArray(value) && value.every(isString);
}

function isNullable<T>(guard: Guard<T>): Guard<T | null> {
  return (value: unknown): value is T | null => value === null || guard(value);
}

function hasFields(value: unknown, fields: Record<string, Guard<unknown>>): value is Record<string, unknown> {
  return isObject(value) && Object.entries(fields).every(([name, guard]) => guard(value[name]));
}

export function isSubmitTicketResponse(value: unknown): value is SubmitTicketResponse {
  return hasFields(value, { id: isString, status: isString });
}

export function isTicketResponse(value: unknown): value is TicketResponse {
  return hasFields(value, { id: isString, status: isString, answer: isNullable(isString) });
}

export function isRefundRequest(value: unknown): value is RefundRequest {
  return hasFields(value, {
    id: isString,
    ticketId: isString,
    requesterId: isString,
    orderId: isString,
    paymentIds: isStringArray,
    amount: isNumber,
    approvedAmount: isNullable(isNumber),
    refundedAmount: isNullable(isNumber),
    reservedAmount: isNumber,
    remainingAmount: isNullable(isNumber),
    currency: isString,
    reason: isString,
    status: isString,
    kind: isString,
    createdAt: isString,
    decidedAt: isNullable(isString),
    decidedBy: isNullable(isString),
    approvedBy: isStringArray,
    requiredApprovals: isNumber,
  });
}

export function isRefundRequestList(value: unknown): value is RefundRequestList {
  return isObject(value) && Array.isArray(value.items) && value.items.every(isRefundRequest);
}

export function isRefundTicket(value: unknown): value is RefundTicket {
  return hasFields(value, {
    ticketId: isString,
    requesterId: isString,
    subject: isString,
    body: isString,
    createdAt: isString,
  });
}
