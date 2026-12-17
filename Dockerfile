FROM scratch
COPY --chmod=0555 .local/bin/imap /imap
USER 65532:65532
ENTRYPOINT ["/imap"]
