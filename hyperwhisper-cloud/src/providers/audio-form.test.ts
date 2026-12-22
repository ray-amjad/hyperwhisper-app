import { describe, expect, test } from 'bun:test';
import { AudioForm } from './audio-form';
import { LARGE_UPLOAD_MIN_BYTES } from '../lib/audio-memory';

function audioOf(bytes: number): ArrayBuffer {
  const audio = new Uint8Array(bytes);
  for (let i = 0; i < bytes; i += 4099) audio[i] = i % 251;
  return audio.buffer;
}

function formWith(audio: ArrayBuffer): AudioForm {
  const form = new AudioForm();
  form.append('model', 'scribe "v2"\r\nnext');
  form.append('keyterms', 'Zürich');
  form.append('keyterms', '日本');
  form.append('definition', new Blob(['{"a":1}'], { type: 'application/json' }), 'definition.json');
  form.appendAudio('file', audio, 'audio/wav', 'audio.wav');
  return form;
}

/** Send the body over a real socket and describe what the server parsed. */
async function received(body: FormData | Blob) {
  let parts: unknown[] = [];
  let audioHash = '';
  const server = Bun.serve({
    port: 0,
    async fetch(request) {
      const form = await request.formData();
      parts = [];
      for (const [name, value] of form.entries()) {
        if (typeof value === 'string') {
          parts.push([name, value]);
          continue;
        }
        const file = value as File;
        parts.push([name, file.name, file.type.split(';')[0], file.size]);
        if (name === 'file') audioHash = String(Bun.hash(await file.arrayBuffer()));
      }
      return new Response('ok');
    },
  });
  try {
    const response = await fetch(server.url, { method: 'POST', body });
    expect(response.status).toBe(200);
  } finally {
    server.stop(true);
  }
  return { parts, audioHash };
}

describe('AudioForm', () => {
  test('uses the runtime FormData below the large-upload size', () => {
    expect(formWith(audioOf(LARGE_UPLOAD_MIN_BYTES - 1)).body()).toBeInstanceOf(FormData);
    expect(formWith(audioOf(LARGE_UPLOAD_MIN_BYTES)).body()).toBeInstanceOf(Blob);
  });

  test('a server parses the same parts, in the same order, from both forms', async () => {
    const small = await received(formWith(audioOf(5000)).body());
    const audio = audioOf(LARGE_UPLOAD_MIN_BYTES);
    const large = await received(formWith(audio).body());

    expect(large.audioHash).toBe(String(Bun.hash(audio)));
    expect(large.parts).toEqual([
      ['model', 'scribe "v2"\r\nnext'],
      ['keyterms', 'Zürich'],
      ['keyterms', '日本'],
      ['definition', 'definition.json', 'application/json', 7],
      // The type as Bun's own parser names it for the FormData body too.
      ['file', 'audio.wav', (small.parts[4] as string[])[2], audio.byteLength],
    ]);
    expect(small.parts.slice(0, 4)).toEqual(large.parts.slice(0, 4));
  });

  test('sends the same bytes as FormData, apart from the boundary', async () => {
    const wire = async (audioBytes: number) => {
      const form = new AudioForm();
      form.append('a\nb "c"', 'one\ntwo\rthree\r\nfour');
      form.appendAudio('odd', new ArrayBuffer(3), 'audio/wäv', 'é"\n.wav');
      form.appendAudio('params', new ArrayBuffer(3), 'audio/WebM;codecs=opus', 'a.webm');
      form.appendAudio('file', new ArrayBuffer(audioBytes), 'audio/wav', 'audio.wav');
      const request = new Request('http://localhost', { method: 'POST', body: form.body() });
      const boundary = request.headers.get('content-type')!.split('boundary=')[1].replaceAll('"', '');
      return (await request.text()).replaceAll(boundary, 'BOUNDARY').replace(/\0+/g, '');
    };
    expect(await wire(LARGE_UPLOAD_MIN_BYTES)).toBe(await wire(5));
  });

  test('escapes quotes and line breaks in names, so a value cannot add a header', async () => {
    const form = new AudioForm();
    form.appendAudio('file', audioOf(LARGE_UPLOAD_MIN_BYTES), 'audio/wav', 'a"\r\nX: y.wav');
    const head = await (form.body() as Blob).slice(0, 300).text();
    expect(head).toContain('filename="a%22%0D%0AX: y.wav"');
  });
});
