import React from 'react';

const paths={
  login:'M13 4h7v16h-7M3 12h12m-5-5 5 5-5 5', add:'M12 5v14M5 12h14', role:'M4 16v4h4L20 8l-4-4zM13 7l4 4',
  key:'M14 4a5 5 0 1 1-2 9l-6 6H3v-3l7-7a5 5 0 0 1 4-5zM16 7h.01',
  more:'M4 12h2m5 0h2m5 0h2', save:'m4 12 5 5L20 6', close:'m6 6 12 12M18 6 6 18',
  folder:'M3 7V5h6l2 2h10v12H3z', access:'M12 3l8 3v5c0 5-4 8-8 10-4-2-8-5-8-10V6z',
  settings:'M3 7h8m5 0h5M3 17h3m5 0h10M16 7a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0M11 17a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0',
  trash:'M4 6h16M9 6V3h6v3M6 6l1 15h10l1-15M10 10v7m4-7v7',
  power:'M12 2v10M7 5a8 8 0 1 0 10 0', scan:'M4 11a8 8 0 1 1 2 7M4 4v7h7',
  next:'m9 5 7 7-7 7', back:'m15 5-7 7 7 7', menu:'M3 6h18M3 12h18M3 18h18'
};

export function Action({icon,label,href,primary=false,danger=false,...props}){
  const Tag=href?'a':'button';
  return <Tag {...props} href={href} aria-label={label} title={label}
    className={'icon-action '+(primary?'primary':danger?'danger':'quiet')}>
    <svg aria-hidden="true" width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round"><path d={paths[icon]}/></svg>
  </Tag>;
}
