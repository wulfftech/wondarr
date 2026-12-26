import '@mantine/core/styles.css';
import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { RequestRoot } from './RequestRoot';

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <RequestRoot />
  </StrictMode>,
);
