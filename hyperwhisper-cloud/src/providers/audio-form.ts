// MULTIPART AUDIO BODIES
//
// `new Blob([audio])` inside a FormData copies the audio, and `fetch` copies it
// again when it serializes the form: with the original, three times the upload.
// For a 128 MB file that alone is 384 MB. From LARGE_UPLOAD_MIN_BYTES up this
// builds the serialized body once, as a single Blob `fetch` sends without
// another copy. Below it, the runtime's own FormData is used unchanged.

import { LARGE_UPLOAD_MIN_BYTES } from '../lib/audio-memory';

interface Part {
  name: string;
  value: string | Blob | ArrayBuffer;
  type?: string;
  filename?: string;
}

// These three match what the FormData serializer does, so a provider gets the
// same bytes above and below LARGE_UPLOAD_MIN_BYTES.

function crlf(value: string): string {
  return value.replace(/\r\n|\r|\n/g, '\r\n');
}

function escapeName(value: string): string {
  return value.replace(/\r/g, '%0D').replace(/\n/g, '%0A').replace(/"/g, '%22');
}

/** A type a Blob rejects (non-ASCII, say) becomes the generic one, never a broken header. */
function partType(type: string | undefined): string {
  return new Blob([], { type }).type || 'application/octet-stream';
}

export class AudioForm {
  private readonly parts: Part[] = [];

  /** A text field, or a Blob part with a filename. */
  append(name: string, value: string | Blob, filename?: string): void {
    this.parts.push({ name, value, filename, type: typeof value === 'string' ? undefined : value.type });
  }

  /** The audio part. Not copied until `body()`. */
  appendAudio(name: string, audio: ArrayBuffer, type: string, filename: string): void {
    this.parts.push({ name, value: audio, type, filename });
  }

  /**
   * The request body, parts in append order. Pass it to `fetch` without a
   * Content-Type header: both forms carry their own multipart boundary.
   */
  body(): FormData | Blob {
    const large = this.parts.some(({ value }) =>
      value instanceof ArrayBuffer && value.byteLength >= LARGE_UPLOAD_MIN_BYTES);
    return large ? this.serialized() : this.formData();
  }

  private formData(): FormData {
    const form = new FormData();
    for (const { name, value, type, filename } of this.parts) {
      if (typeof value === 'string') {
        form.append(name, value);
      } else {
        const blob = value instanceof ArrayBuffer ? new Blob([value], { type }) : value;
        form.append(name, blob, filename);
      }
    }
    return form;
  }

  private serialized(): Blob {
    // Lowercase only: a Blob lowercases its `type`, so a capital here would make
    // the Content-Type header name a boundary the body does not contain.
    const boundary = `----hyperwhisper${crypto.randomUUID().replaceAll('-', '')}`;
    const chunks: BlobPart[] = [];
    for (const { name, value, type, filename } of this.parts) {
      let head = `--${boundary}\r\nContent-Disposition: form-data; name="${escapeName(crlf(name))}"`;
      if (typeof value !== 'string') {
        head += `; filename="${escapeName(filename ?? 'blob')}"\r\nContent-Type: ${partType(type)}`;
      }
      chunks.push(`${head}\r\n\r\n`, typeof value === 'string' ? crlf(value) : value, '\r\n');
    }
    chunks.push(`--${boundary}--\r\n`);
    return new Blob(chunks, { type: `multipart/form-data; boundary=${boundary}` });
  }
}
