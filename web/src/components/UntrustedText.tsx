interface UntrustedTextProps {
  label: string;
  text: string;
}

/**
 * The one place untrusted text (customer- or model-written) is shown. The text is a React text child, so it is never
 * parsed as HTML or markdown, and it is labelled so the reader knows not to trust it.
 */
export function UntrustedText({ label, text }: UntrustedTextProps) {
  return (
    <figure className="untrusted">
      <figcaption className="untrusted-label">{label}</figcaption>
      <blockquote className="untrusted-text">{text}</blockquote>
    </figure>
  );
}
