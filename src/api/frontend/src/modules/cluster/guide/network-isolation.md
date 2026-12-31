# Check network isolation

vPole keeps tenants apart with Kubernetes network policies. Every cluster accepts them, but not every network plugin applies them. This check shows in a few minutes what your cluster does.

You need `kubectl` with access to the cluster, and the right to create a namespace.

## Start two pods

Save this as `pods.yaml`. The pod `server` listens on the ports 8080 and 8081, and the pod `client` tries to reach it.

```yaml
apiVersion: v1
kind: Namespace
metadata:
    name: vpole-check
---
apiVersion: v1
kind: Pod
metadata:
    name: server
    namespace: vpole-check
    labels:
        app: server
spec:
    automountServiceAccountToken: false
    securityContext:
        runAsNonRoot: true
        runAsUser: 65532
        seccompProfile:
            type: RuntimeDefault
    containers:
        - name: main
          image: docker.io/library/busybox:1.37.0
          command: [sh, -c, 'httpd -p 8080 && exec httpd -f -p 8081']
          securityContext:
              allowPrivilegeEscalation: false
              capabilities:
                  drop: [ALL]
---
apiVersion: v1
kind: Pod
metadata:
    name: client
    namespace: vpole-check
    labels:
        app: client
spec:
    automountServiceAccountToken: false
    terminationGracePeriodSeconds: 1
    securityContext:
        runAsNonRoot: true
        runAsUser: 65532
        seccompProfile:
            type: RuntimeDefault
    containers:
        - name: main
          image: docker.io/library/busybox:1.37.0
          command: [sleep, '3600']
          securityContext:
              allowPrivilegeEscalation: false
              capabilities:
                  drop: [ALL]
```

Create the pods and wait until they run:

```sh
kubectl apply -f pods.yaml
kubectl wait -n vpole-check --for=condition=Ready \
  pod/server pod/client --timeout=120s
```

## Try three connections

Read the address of the server first. Use the same Bash window for the rest of the check, because it keeps the address:

```sh
SERVER=$(kubectl get pod server -n vpole-check \
  -o 'jsonpath={.status.podIP}')
```

The first two connections go to the server, the third goes to the Kubernetes API:

```sh
kubectl exec -n vpole-check client -- nc -zv -w 3 $SERVER 8080
kubectl exec -n vpole-check client -- nc -zv -w 3 $SERVER 8081
kubectl exec -n vpole-check client -- sh -c \
  'nc -zv -w 3 $KUBERNETES_SERVICE_HOST $KUBERNETES_SERVICE_PORT'
```

A connection that works ends with `open`. One that is closed ends with `command terminated with exit code 1`.

There are no rules yet, so all three must be open. If one is closed, something else blocks it, and this check cannot say anything about your cluster.

## Add the rules

Save this as `rules.yaml`. The client may only reach the server, and the server accepts the client only on port 8081.

```yaml
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
    name: server
    namespace: vpole-check
spec:
    podSelector:
        matchLabels:
            app: server
    policyTypes: [Ingress]
    ingress:
        - from:
              - podSelector:
                    matchLabels:
                        app: client
          ports:
              - port: 8081
---
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
    name: client
    namespace: vpole-check
spec:
    podSelector:
        matchLabels:
            app: client
    policyTypes: [Egress]
    egress:
        - to:
              - podSelector:
                    matchLabels:
                        app: server
```

Add them, wait half a minute, and try the three connections again:

```sh
kubectl apply -f rules.yaml
```

## Read the result

| Connection        | Without rules | With rules |
| ----------------- | ------------- | ---------- |
| Server, port 8080 | open          | closed     |
| Server, port 8081 | open          | open       |
| Kubernetes API    | open          | closed     |

- If your result is the same as the table, the cluster applies network policies. Choose **Yes, I checked it**.
- If a connection that must be closed is still open after some minutes, the cluster does not apply them. Tenants could then reach each other.
- If port 8081 is closed too, the cluster blocks more than the rules say. Look at your network plugin before you answer.

Delete the namespace when you are done:

```sh
kubectl delete namespace vpole-check
```

## From the start of a pod

Some clusters apply the rules only some seconds after a pod has started. K3s with its own network policy controller is one of them. The check above does not show this, because its pods already run.

If you are not sure, choose **No, or not sure**. New pods then wait until their rules work, and nothing else changes. If you want to know, [start pods that try a closed address at once](https://github.com/vpole-cloud/vpole/blob/master/docs/deployment-targets.md#the-start-of-a-pod).
