import { MusicVideoPanel, MusicVideoView } from '../../components/MusicVideoModal';
import { Block } from './Facts';

/** The song page's video tab: the manage view while the song holds a video, the candidates while it does not. */
export function MusicVideoTab({
  songId,
  durationMs,
  readOnly = false,
}: {
  songId: number;
  durationMs: number | null;
  readOnly?: boolean;
}) {
  return (
    <Block title="Music video">
      {readOnly ? <MusicVideoView songId={songId} /> : <MusicVideoPanel songId={songId} songDurationMs={durationMs} />}
    </Block>
  );
}
