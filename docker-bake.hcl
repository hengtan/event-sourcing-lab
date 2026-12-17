variable "PREFIX" {
  default = "lab"
}

variable "TAG" {
  default = "local"
}

variable "SOURCE" {
  default = ""
}

variable "REVISION" {
  default = ""
}

variable "CACHE" {
  default = ""
}

variable "SERVICES" {
  default = [
    "accounts", "agenttools", "alertsink", "bff", "orders", "inventory", "payments", "invoices", "notifications", "antifraud",
    "fakebank", "fakeservicebus", "gateway", "identity", "ledger", "transfers",
  ]
}

group "default" {
  targets = ["services", "docs", "study", "console"]
}

target "_common" {
  context = "."
  labels = {
    "org.opencontainers.image.source"   = SOURCE
    "org.opencontainers.image.revision" = REVISION
  }
}

target "services" {
  inherits   = ["_common"]
  name       = svc
  matrix     = { svc = SERVICES }
  dockerfile = "src/Services/Dockerfile"
  target     = svc
  tags       = ["${PREFIX}/${svc}:${TAG}"]
  cache-from = CACHE == "" ? [] : ["type=${CACHE},scope=services"]
  cache-to   = CACHE == "" || svc != "accounts" ? [] : ["type=${CACHE},mode=max,scope=services"]
}

target "docs" {
  inherits   = ["_common"]
  dockerfile = "docs-public/Dockerfile"
  tags       = ["${PREFIX}/docs:${TAG}"]
  cache-from = CACHE == "" ? [] : ["type=${CACHE},scope=docs"]
  cache-to   = CACHE == "" ? [] : ["type=${CACHE},mode=max,scope=docs"]
}

target "study" {
  inherits   = ["_common"]
  dockerfile = "docs-site/Dockerfile"
  args = {
    DOCS_BASE_URL = "/estudo/"
    DOCS_DIR      = "estudo"
    DOCS_URL      = "https://lab.mocktstudio.com"
  }
  tags       = ["${PREFIX}/study:${TAG}"]
  cache-from = CACHE == "" ? [] : ["type=${CACHE},scope=study"]
  cache-to   = CACHE == "" ? [] : ["type=${CACHE},mode=max,scope=study"]
}

target "console" {
  inherits   = ["_common"]
  dockerfile = "clients/web/Dockerfile"
  tags       = ["${PREFIX}/console:${TAG}"]
  cache-from = CACHE == "" ? [] : ["type=${CACHE},scope=console"]
  cache-to   = CACHE == "" ? [] : ["type=${CACHE},mode=max,scope=console"]
}

target "release" {
  inherits   = ["_common"]
  dockerfile = "deploy/release/Dockerfile"
  tags       = ["${PREFIX}/release:${TAG}"]
}
