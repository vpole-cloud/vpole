{{- define "vpole-telemetry.image" -}}
{{ .Values.image.repository }}:{{ .Values.image.tag }}{{ with .Values.image.digest }}@{{ . }}{{ end }}
{{- end }}

{{- define "vpole-telemetry.labels" -}}
app.kubernetes.io/name: vpole-telemetry
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- /* The pod labels are the identity. Workloads cannot set them, and the namespace has to name the same tenant. */}}
{{- define "vpole-telemetry.extract" -}}
extract:
  metadata: [k8s.namespace.name, k8s.pod.name, k8s.pod.uid, k8s.node.name]
  labels:
    - { tag_name: vpole.tenant.id, key: vpole.cloud/tenant-id, from: pod }
    - { tag_name: vpole.resource_group.id, key: vpole.cloud/resource-group-id, from: pod }
    - { tag_name: vpole.resource.id, key: vpole.cloud/resource-id, from: pod }
    - { tag_name: vpole.resource_deployment.id, key: vpole.cloud/resource-deployment-id, from: pod }
    - { tag_name: vpole.namespace.tenant.id, key: vpole.cloud/tenant-id, from: namespace }
{{- end }}

{{- /*
k8s_attributes keeps an attribute that already exists, so claimed identity has to go first. The resource is cleaned by its
own processor: transform runs a list of statements in one inferred context, and a statement about span events would leave
out every span that has none.
*/}}
{{- define "vpole-telemetry.strip" -}}
resource/strip:
  attributes: [{ pattern: {{ .resource | quote }}, action: delete }]
transform/strip:
  error_mode: propagate
  {{- $statement := `delete_matching_keys(%s.attributes, "^(vpole|k8s)[.]")` }}
  log_statements:
    - { context: scope, statements: [{{ printf $statement "scope" | squote }}] }
    - { context: log, statements: [{{ printf $statement "log" | squote }}] }
  metric_statements:
    - { context: scope, statements: [{{ printf $statement "scope" | squote }}] }
    - { context: datapoint, statements: [{{ printf $statement "datapoint" | squote }}] }
  {{- if .traces }}
  trace_statements:
    - { context: scope, statements: [{{ printf $statement "scope" | squote }}] }
    - { context: span, statements: [{{ printf $statement "span" | squote }}] }
    - { context: spanevent, statements: [{{ printf $statement "spanevent" | squote }}] }
  {{- end }}
{{- end }}

{{- define "vpole-telemetry.unknown" -}}
resource.attributes["vpole.resource.id"] == nil or resource.attributes["vpole.tenant.id"] == nil or resource.attributes["vpole.tenant.id"] != resource.attributes["vpole.namespace.tenant.id"]
{{- end }}

{{- define "vpole-telemetry.exporter" -}}
endpoint: dns:///{{ .root.Values.exporter.host }}:{{ .root.Values.exporter.port }}
balancer_name: round_robin
compression: gzip
tls:
  ca_file: /etc/vpole-telemetry/tls/ca.crt
  cert_file: /etc/vpole-telemetry/tls/tls.crt
  key_file: /etc/vpole-telemetry/tls/tls.key
  reload_interval: 1m
{{- end }}

{{- define "vpole-telemetry.telemetry" -}}
logs:
  # Every failure has to be visible, not a sample of them.
  sampling: { enabled: false }
metrics:
  level: normal
  readers:
    - pull:
        exporter:
          prometheus: { host: 127.0.0.1, port: 8888 }
{{- end }}
