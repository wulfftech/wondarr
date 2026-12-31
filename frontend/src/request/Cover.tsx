import { Image, UnstyledButton } from '@mantine/core';
import { Disc3, Play, Square, UserRound } from 'lucide-react';
import { use, useEffect, useState } from 'react';
import { RequestApiContext, type RequestKind, type SearchResult } from './api';
import classes from './RequestApp.module.css';

/** The 56 px cover or picture, or a placeholder when there is none or it does not load. */
export function Cover({ url, kind }: { url: string | null; kind: RequestKind }) {
  const [failed, setFailed] = useState(false);

  if (url === null || url === '' || failed) {
    const Icon = kind === 'artist' ? UserRound : Disc3;

    return (
      <span className={classes.noCover}>
        <Icon size={26} aria-hidden />
      </span>
    );
  }

  return (
    <Image
      src={url}
      alt=""
      w={56}
      h={56}
      flex="none"
      radius="sm"
      fit="cover"
      referrerPolicy="no-referrer"
      onError={() => setFailed(true)}
    />
  );
}

/** The one element the page plays through, so a new preview stops the last one. */
const player = { audio: null as HTMLAudioElement | null, stop: null as (() => void) | null };

/** A song's cover, which plays its preview when there is one. */
export function PreviewCover({ song }: { song: SearchResult }) {
  const { call } = use(RequestApiContext);
  const [playing, setPlaying] = useState(false);
  const [unavailable, setUnavailable] = useState(song.deezerId === null && song.isrc === null);

  useEffect(
    () => () => {
      if (playing) {
        player.audio?.pause();
        player.stop = null;
      }
    },
    [playing],
  );

  if (unavailable) {
    return <Cover url={song.coverUrl} kind="song" />;
  }

  const toggle = async () => {
    if (playing) {
      player.audio?.pause();
      player.stop = null;
      setPlaying(false);

      return;
    }

    try {
      const query: Record<string, string> =
        song.deezerId === null ? { isrc: song.isrc ?? '' } : { deezerId: String(song.deezerId) };
      const { url } = await call<{ url: string }>(`preview?${new URLSearchParams(query).toString()}`);
      const stop = () => setPlaying(false);

      player.stop?.();
      player.audio ??= new Audio();
      player.audio.src = url;
      player.audio.onended = stop;
      player.stop = stop;
      setPlaying(true);
      await player.audio.play();
    } catch {
      setPlaying(false);
      setUnavailable(true);
    }
  };

  return (
    <UnstyledButton
      className={classes.preview}
      aria-label={`Preview ${song.title}`}
      aria-pressed={playing}
      onClick={() => void toggle()}
    >
      <Cover url={song.coverUrl} kind="song" />
      <span className={classes.previewIcon}>{playing ? <Square size={12} /> : <Play size={14} />}</span>
    </UnstyledButton>
  );
}
