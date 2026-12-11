import React from "react";
import ScalarReference from "../components/ScalarReference.js";
import Layout from "@theme/Layout";
import useDocusaurusContext from "@docusaurus/useDocusaurusContext";

export default function Api() {
  const { i18n } = useDocusaurusContext();
  const en = i18n.currentLocale === "en";
  return (
    <Layout
      title={en ? "API reference" : "Referência da API"}
      description={en ? "Interactive reference of the eleven service contracts." : "Referência interativa dos onze contratos de serviço."}
      noFooter
    >
      <h1 className="sr-only">{en ? "API reference" : "Referência da API"}</h1>
      <ScalarReference />
    </Layout>
  );
}
