import os,stat,sys
# Q6 input copy (DESIGN-B r3.1 D2, r3.2 E2): run as python3 -I -S <private>/q6-copy.py SRC DST NAME...
# Each SRC/NAME: no link, no blocking, a regular file of at most 2 MiB, read to EOF; written as DST/NAME, new, 0400.
M=2097152
src,dst=sys.argv[1],sys.argv[2]
for n in sys.argv[3:]:
    try:
        if "/" in n or n in ("",".",".."):raise ValueError("not a plain name")
        f=os.open(os.path.join(src,n),os.O_RDONLY|os.O_NOFOLLOW|os.O_NONBLOCK|os.O_CLOEXEC)
        try:
            s=os.fstat(f)
            if not stat.S_ISREG(s.st_mode):raise ValueError("not a regular file")
            if s.st_size>M:raise ValueError("larger than 2 MiB")
            b=bytearray()
            while True:
                x=os.read(f,65536)
                if not x:break
                b+=x
                if len(b)>M:raise ValueError("larger than 2 MiB")
        finally:os.close(f)
        g=os.open(os.path.join(dst,n),os.O_WRONLY|os.O_CREAT|os.O_EXCL|os.O_NOFOLLOW|os.O_CLOEXEC,0o400)
        try:
            v=memoryview(b)
            while v:v=v[os.write(g,v):]
        finally:os.close(g)
    except (OSError,ValueError) as e:
        print("Q6 FAILED: copy: "+n+": "+(e.strerror if isinstance(e,OSError) and e.strerror else str(e)),flush=True)
        sys.exit(6)
