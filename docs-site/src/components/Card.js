import React from "react";
import Link from "@docusaurus/Link";
import useBaseUrl from "@docusaurus/useBaseUrl";

export function Cards({ children }) {
  return <div className="lab-cards">{children}</div>;
}

export function Icon({ name, size = 24 }) {
  const url = useBaseUrl(`icones/${name}.svg`);
  return <span aria-hidden="true" className="lab-icon" style={{ width: size, height: size, WebkitMaskImage: `url(${url})`, maskImage: `url(${url})` }} />;
}

export default function Card({ icon, to, title, children }) {
  return (
    <Link className="lab-card" to={to}>
      <Icon name={icon} />
      <span className="lab-card-title">{title}</span>
      <span className="lab-card-text">{children}</span>
    </Link>
  );
}
