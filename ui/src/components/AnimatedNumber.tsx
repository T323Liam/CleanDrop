import { useEffect, useRef, useState } from 'react';
import { animate } from 'framer-motion';

interface AnimatedBytesProps {
  value: number;
  className?: string;
}

export function AnimatedBytes({ value, className }: AnimatedBytesProps) {
  const [display, setDisplay] = useState(value);
  const currentRef = useRef(value);

  useEffect(() => {
    const controls = animate(currentRef.current, value, {
      duration: 0.7,
      ease: [0.22, 1, 0.36, 1],
      onUpdate: (latest) => {
        currentRef.current = latest;
        setDisplay(latest);
      }
    });
    return () => controls.stop();
  }, [value]);

  const formatted = formatBytesSmooth(display);
  return <span className={className}>{formatted}</span>;
}

function formatBytesSmooth(bytes: number): string {
  if (!bytes || bytes <= 0) return '0 MB';
  if (bytes < 1024) {
    return `${Math.round(bytes)} B`;
  }
  const kb = bytes / 1024;
  if (kb < 1024) {
    return `${kb >= 100 ? kb.toFixed(0) : kb.toFixed(1)} KB`;
  }
  const mb = kb / 1024;
  if (mb >= 1024) {
    return `${(mb / 1024).toFixed(2)} GB`;
  }
  if (mb >= 10) {
    return `${mb.toFixed(0)} MB`;
  }
  return `${mb.toFixed(1)} MB`;
}
