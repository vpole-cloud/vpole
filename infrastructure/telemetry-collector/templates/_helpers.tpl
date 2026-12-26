{{- define "vpole-telemetry.image" -}}
{{ .Values.image.repository }}:{{ .Values.image.tag }}{{ with .Values.image.digest }}@{{ . }}{{ end }}
{{- end }}

{{- define "vpole-telemetry.labels" -}}
app.kubernetes.io/name: vpole-telemetry
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- /*
files/sources.json says what is gathered from the pods of a resource type, by the value of their type label: names of the
containers with logs, and "container;port name" of metrics endpoints. The labels of a resource can also be on pods that are
only an internal part of it, such as the PostgreSQL cluster of a replicated SeaweedFS. A test compares the file with the
sources that the features declare.
*/}}
{{- define "vpole-telemetry.sources" -}}
{{- $rules := list }}
{{- $kind := .kind }}
{{- range $type, $sources := .root.Files.Get "files/sources.json" | fromJson }}
{{- range $source := get $sources $kind }}
{{- $rules = append $rules (printf "%s;%s" $type (eq $source "*" | ternary ".*" $source)) }}
{{- end }}
{{- end }}
{{- join "|" $rules }}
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
    - { tag_name: vpole.resource.type, key: vpole.cloud/resource-type, from: pod }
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
    - { context: metric, statements: ['delete_matching_keys(metric.metadata, "^(vpole|k8s)[.]")'] }
    - { context: exemplar, statements: ['delete_matching_keys(exemplar.filtered_attributes, "^(vpole|k8s)[.]")'] }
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

{{- define "vpole-telemetry.internal" -}}
attributes:
  - { key: vpole.namespace.tenant.id, action: delete }
  - { key: vpole.resource.type, action: delete }
{{- end }}

{{- /*
One request holds data of several tenants, and the exporter refuses one of more than 4 MiB as a whole. So requests are split
before they are sent. The sender still gets the answer of the exporter, because the queue waits for it.
*/}}
{{- define "vpole-telemetry.split" -}}
enabled: true
wait_for_result: true
sizer: bytes
queue_size: 33554432
batch: { sizer: bytes, min_size: 0, max_size: 1048576, flush_timeout: 200ms }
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
