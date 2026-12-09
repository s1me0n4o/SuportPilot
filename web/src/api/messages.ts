import type { ApiError } from './gatewayClient';

// Fixed messages for each error kind. Server titles are shown as plain text by the caller; nothing here echoes a key.
export const ERROR_MESSAGES = {
  unauthorized: 'The key was not accepted. Check the key and set it again.',
  forbidden: 'This key is not allowed to do this. Check that it has the right role.',
  notFound: 'Not found. It may belong to another tenant or no longer exist.',
  tooLarge: 'The request is too large.',
  rateLimited: 'Too many requests with this key. Wait a minute, then try again.',
  unavailable: 'The service is unavailable right now. Try again later.',
  timeout: 'The request timed out. Try again.',
  network: 'The Gateway could not be reached. Is it running?',
  invalidResponse: 'The Gateway sent an unexpected response.',
  validation: 'The request was not valid.',
  conflict: 'The request conflicts with the current state.',
} as const satisfies Record<ApiError['kind'], string>;

export function errorMessage(error: ApiError): string {
  if (error.kind === 'validation' || error.kind === 'conflict') {
    return error.title ?? ERROR_MESSAGES[error.kind];
  }

  return ERROR_MESSAGES[error.kind];
}
