import { isValidAmount } from '../api/gatewayClient';

export const UNKNOWN_AMOUNT = 'unknown (marketplace not readable)';

/** An amount from the Gateway with two decimals and its currency, or the unknown text for null. */
export function formatAmount(amount: number | null, currency: string): string {
  return amount === null ? UNKNOWN_AMOUNT : `${amount.toFixed(2)} ${currency}`;
}

/** A validated decimal string with exactly two decimals, by string operations only ("225.5" becomes "225.50"). */
export function formatDecimalText(amount: string): string {
  const [whole = '0', fraction = ''] = amount.split('.');
  return `${whole.replace(/^0+(?=\d)/, '')}.${fraction.padEnd(2, '0')}`;
}

/** Whole cents of a validated decimal string, without float arithmetic. */
function centsOfText(amount: string): number {
  const [whole = '0', fraction = ''] = amount.split('.');
  return Number(whole) * 100 + Number(fraction.padEnd(2, '0'));
}

/** Whole cents of a Gateway amount (a JSON number with at most two decimals). */
function centsOf(amount: number): number {
  return Math.round(amount * 100);
}

/**
 * Why an entered approval amount is refused, or null when it may be sent. Empty means the full amount and is always
 * allowed here (the Gateway still checks it).
 */
export function approvalAmountError(input: string, amount: number, remainingAmount: number | null, currency: string): string | null {
  if (input === '') {
    return null;
  }

  if (!isValidAmount(input)) {
    return 'Enter an amount above zero with at most two decimal places, for example 225.50.';
  }

  const cents = centsOfText(input);
  if (cents > centsOf(amount)) {
    return `The amount must be at most the requested ${formatAmount(amount, currency)}.`;
  }

  if (remainingAmount !== null && cents > centsOf(remainingAmount)) {
    return `The amount must be at most the remaining ${formatAmount(remainingAmount, currency)}.`;
  }

  return null;
}
