import React from "react";
import icons from "../generated/icons.json";
import { Icon } from "./Card.js";

export default function IconGrid() {
  return (
    <ul className="lab-icons">
      {icons.map((name) => (
        <li key={name}>
          <Icon name={name} size={28} />
          <code>{name}</code>
        </li>
      ))}
    </ul>
  );
}
