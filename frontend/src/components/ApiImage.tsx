import { Image, type ImageProps } from '@mantine/core';
import { useEffect, useState, type ReactNode } from 'react';
import { apiOrigin } from '../api/client';
import { useAppConfig } from '../api/context';

interface ApiImageProps extends Omit<ImageProps, 'src'> {
  /** The API path, from the URL base on: `/api/v1/…`. */
  path: string;
  /** Shown while the picture loads. */
  pending?: ReactNode;
  /** Shown when there is no picture. */
  fallback?: ReactNode;
}

/**
 * A picture the API serves. An `<img>` cannot send the API key, and the API answers 401 without it, so the
 * picture is fetched with the key and shown from memory.
 */
export function ApiImage({ path, pending = null, fallback = null, ...image }: ApiImageProps) {
  const config = useAppConfig();
  const [loaded, setLoaded] = useState<{ path: string; src: string | null } | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    let objectUrl: string | null = null;

    const load = async () => {
      try {
        const response = await fetch(`${apiOrigin(config)}${path}`, {
          headers: { 'X-Api-Key': config.apiKey },
          credentials: 'same-origin',
          signal: controller.signal,
        });
        const blob = response.ok ? await response.blob() : null;

        if (controller.signal.aborted) {
          return;
        }

        objectUrl = blob === null ? null : URL.createObjectURL(blob);
        setLoaded({ path, src: objectUrl });
      } catch {
        if (!controller.signal.aborted) {
          setLoaded({ path, src: null });
        }
      }
    };

    void load();

    return () => {
      controller.abort();

      if (objectUrl !== null) {
        URL.revokeObjectURL(objectUrl);
      }
    };
  }, [config, path]);

  if (loaded?.path !== path) {
    return pending;
  }

  return loaded.src === null ? (
    fallback
  ) : (
    <Image {...image} src={loaded.src} alt="" onError={() => setLoaded({ path, src: null })} />
  );
}
